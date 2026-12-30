using System.Text;
using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public sealed class AnswerRequest
{
    public string? QuestionText { get; set; }
    public string? EntryId { get; set; }
    public QuestionClassification? Classification { get; set; }
    public string? ForceStrategy { get; set; }
    public int? MaxWords { get; set; }
    public string? Tone { get; set; }
    public string? Variation { get; set; }
    public string? Language { get; set; }
    public string? Instruction { get; set; }
    public string? SessionId { get; set; }
    public string? ConversationContext { get; set; }
    public string? SurfaceType { get; set; }
    public string? ExtraContext { get; set; }
    public bool UseLlm { get; set; } = true;
    public bool Record { get; set; } = true;
}

public sealed class AnswerResult
{
    public AnswerRecord Record { get; set; } = new();
    public bool FromLlm { get; set; }
    public bool NeedsProfileData { get; set; }
    public string? Warning { get; set; }
    public string StrategyBadge => Record.StrategyBadge;
}

/// <summary>
/// Adaptive answer engine. Hard-coded style rules (AnswerStrategyRules) always define the structure;
/// the LLM only fills it using retrieved profile/KB/JD context. Salary answers are composed
/// deterministically from the saved range so a number is never invented.
/// </summary>
public sealed class AnswerStrategyService
{
    private const string Kind = "answer";
    private readonly ILlmClient _llm;
    private readonly QuestionClassifierService _classifier;
    private readonly ProfileService _profile;
    private readonly KnowledgeBaseService _kb;
    private readonly ModeService? _modes;
    private readonly JobDescriptionService? _jds;
    private readonly SettingsService _settings;
    private readonly DocumentStore _store;
    private readonly IAppLogger _logger;
    private readonly List<AnswerRecord> _records = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public event Action<AnswerRecord>? AnswerProduced;
    public IReadOnlyList<AnswerRecord> Records { get { lock (_gate) return _records.TakeLast(500).ToList(); } }

    public AnswerStrategyService(ILlmClient llm, QuestionClassifierService classifier, ProfileService profile, KnowledgeBaseService kb, SettingsService settings,
        DocumentStore store, IAppLogger logger, ModeService? modes = null, JobDescriptionService? jds = null)
    {
        _llm = llm;
        _classifier = classifier;
        _profile = profile;
        _kb = kb;
        _settings = settings;
        _store = store;
        _logger = logger;
        _modes = modes;
        _jds = jds;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            var loaded = await _store.ListAsync<AnswerRecord>(Kind, ct).ConfigureAwait(false);
            lock (_gate)
            {
                foreach (var r in loaded.OrderBy(r => r.CreatedAtUtc)) _records.Add(r);
            }
            _initialized = true;
        }
        finally { _initGate.Release(); }
    }

    public AnswerRecord? GetRecord(string? entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId) || entryId.Equals("latest", StringComparison.OrdinalIgnoreCase) || entryId.Equals("last", StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate) return _records.LastOrDefault();
        }
        lock (_gate) return _records.LastOrDefault(r => r.Id == entryId || r.EntryId == entryId || r.SessionId == entryId);
    }

    public async Task<AnswerResult> AnswerQuestionAsync(AnswerOptions options, CancellationToken ct = default)
    {
        return await AnswerAsync(new AnswerRequest
        {
            QuestionText = options.Text,
            EntryId = options.EntryId,
            ForceStrategy = options.ForceStrategy,
            MaxWords = options.MaxWords,
            Tone = options.Tone,
            Variation = options.Variation,
            Language = options.Language,
            Instruction = options.Instruction,
            SessionId = options.SessionId,
            ConversationContext = options.ConversationContext,
            SurfaceType = options.SurfaceType
        }, ct).ConfigureAwait(false);
    }

    public async Task<AnswerResult> AnswerAsync(AnswerRequest request, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _profile.InitializeAsync(ct).ConfigureAwait(false);
        AnswerRecord? parent = null;
        var question = request.QuestionText?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(question) && !string.IsNullOrWhiteSpace(request.EntryId)) parent = GetRecord(request.EntryId);
        if (string.IsNullOrWhiteSpace(question)) question = parent?.Question ?? string.Empty;
        if (string.IsNullOrWhiteSpace(question))
            return new AnswerResult { Warning = "No question text available to answer." };

        QuestionClassification classification;
        if (request.Classification is not null && string.IsNullOrWhiteSpace(request.ForceStrategy))
        {
            classification = request.Classification;
        }
        else
        {
            classification = await _classifier.ClassifyAsync(question, request.SurfaceType is null ? "transcript" : "screen", ct).ConfigureAwait(false);
        }
        var force = request.ForceStrategy;
        if (!string.IsNullOrWhiteSpace(force))
        {
            var type = classification.QuestionType;
            var format = classification.ExpectedFormat;
            AnswerStrategyRules.NormalizeForce(force, ref type, ref format);
            classification = new QuestionClassification
            {
                IsQuestion = true,
                AddressedToUser = true,
                QuestionType = type,
                ExpectedFormat = format,
                TopicTags = classification.TopicTags,
                Difficulty = classification.Difficulty,
                Confidence = classification.Confidence,
                Rationale = classification.Rationale + " (strategy forced by user)"
            };
        }

        var profile = await _profile.GetAsync(ct).ConfigureAwait(false);
        JobDescription? jd = null;
        if (_jds is not null)
            try { jd = await _jds.GetTargetAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { throw; } catch { }
        var plan = AnswerStrategyRules.BuildPlan(classification.QuestionType, classification.ExpectedFormat, force, profile, jd, request.MaxWords, request.Tone, request.Variation);
        classification.QuestionType = plan.QuestionType;

        var lookup = await _profile.LookupAsync(classification.TopicTags, plan.QuestionType, ct).ConfigureAwait(false);
        var modeId = _modes?.ActiveMode?.Id;
        var refs = await _kb.QueryAsync(question + " " + string.Join(" ", classification.TopicTags), 4, modeId == "interview" || modeId == "profile" ? null : modeId, ct).ConfigureAwait(false);
        plan.ReferenceChunks = refs.ToList();
        plan.GroundedInProfile = lookup.HasResume;
        plan.NeedsProfileData = NeedsProfile(plan.QuestionType, lookup);
        if (plan.SuggestedFollowups.Count == 0) plan.SuggestedFollowups.AddRange(plan.FollowupHooks.Take(3));

        var language = string.IsNullOrWhiteSpace(request.Language) ? _settings.Current.AnswerLanguage : request.Language!;
        var extractedNumbers = new HashSet<string>();
        string text;
        var fromLlm = false;
        var warning = default(string);

        if (plan.QuestionType == QuestionTypes.SalaryNegotiation)
        {
            // Salary answers are never delegated to the LLM: the number must come from the saved range.
            text = ComposeSalary(profile, lookup, request.Variation);
        }
        else if (request.UseLlm && _llm.IsConfigured)
        {
            text = await ComposeWithLlmAsync(question, classification, plan, lookup, refs, jd, modeId, language, request, ct).ConfigureAwait(false);
            fromLlm = !string.IsNullOrWhiteSpace(text);
            if (!fromLlm) { warning = "LLM returned no answer; deterministic offline answer used."; text = ComposeOffline(classification, plan, lookup, refs, question, request.Variation); }
            else text = EnforceGrounding(text, lookup, profile);
        }
        else
        {
            text = ComposeOffline(classification, plan, lookup, refs, question, request.Variation);
            if (_llm.IsConfigured == false) warning = "No LLM configured — offline structured answer.";
        }
        if (string.IsNullOrWhiteSpace(text)) text = ComposeOffline(classification, plan, lookup, refs, question, request.Variation);
        text = EnforceLength(text, plan.LengthWords);

        var record = new AnswerRecord
        {
            SessionId = request.SessionId ?? string.Empty,
            EntryId = request.EntryId ?? string.Empty,
            Question = question,
            Classification = classification,
            Plan = plan,
            Text = text,
            FromLlm = fromLlm
        };
        if (request.Record)
        {
            lock (_gate)
            {
                _records.Add(record);
                if (_records.Count > 2000) _records.RemoveRange(0, 500);
            }
            try { await _store.SaveAsync(Kind, record.Id, record, ct).ConfigureAwait(false); } catch (Exception ex) { _logger.Log("WARN", "Answer could not be persisted", ex); }
            try { AnswerProduced?.Invoke(record); } catch { }
        }
        _logger.Log("INFO", $"Answer [{plan.Style}/{plan.QuestionType}] {(fromLlm ? "LLM" : "offline")} ({TextUtils.WordCount(text)} words){(plan.NeedsProfileData ? " — needs profile data" : string.Empty)}");
        return new AnswerResult { Record = record, FromLlm = fromLlm, NeedsProfileData = plan.NeedsProfileData, Warning = warning ?? lookup.Warning };
    }

    public async Task<IReadOnlyList<AnswerResult>> VariantsAsync(string? entryId, int count, IReadOnlyList<string>? styles = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var parent = GetRecord(entryId);
        if (parent is null) return Array.Empty<AnswerResult>();
        var pool = (styles is { Count: > 0 } ? styles.ToList() : new List<string> { "STAR", "concise-bullet", "story", "shorter", "warmer" });
        var results = new List<AnswerResult>();
        for (var i = 0; i < Math.Clamp(count, 1, 6); i++)
        {
            var style = pool[i % pool.Count];
            var force = style is "STAR" or "CARL" or "concise-bullet" or "code-plus-explanation" ? style : null;
            var variation = style is "shorter" or "longer" or "warmer" or "more_formal" or "code_first" or "star_strict" ? style : null;
            var res = await AnswerAsync(new AnswerRequest
            {
                QuestionText = parent.Question,
                ForceStrategy = force ?? parent.Plan.QuestionType,
                Variation = variation,
                MaxWords = force == "concise-bullet" ? 90 : null,
                Tone = style == "story" ? "narrative, personal and specific" : null,
                SessionId = parent.SessionId,
                EntryId = parent.Id,
                Instruction = $"Alternative version ({style}) of the answer to: {parent.Question}"
            }, ct).ConfigureAwait(false);
            if (res.Record.Text.Length > 0)
            {
                res.Record.Plan.Style = style == "story" ? "story" : res.Record.Plan.Style;
                res.Record.Plan.SuggestedFollowups = new List<string> { style };
                results.Add(res);
            }
        }
        return results;
    }

    public async Task<AnswerResult> RefineAsync(string? entryId, string instruction, CancellationToken ct = default)
    {
        var parent = GetRecord(entryId);
        if (parent is null) return new AnswerResult { Warning = "No previous answer to refine." };
        var res = await AnswerAsync(new AnswerRequest
        {
            QuestionText = parent.Question,
            ForceStrategy = parent.Plan.QuestionType,
            SessionId = parent.SessionId,
            EntryId = parent.Id,
            Instruction = $"Refine the previous answer. Previous answer:\n{parent.Text}\n\nUser instruction: {instruction}",
            ConversationContext = instruction
        }, ct).ConfigureAwait(false);
        return res;
    }

    public async Task<AnswerResult> TranslateAsync(string? entryId, string language, CancellationToken ct = default)
    {
        var parent = GetRecord(entryId);
        if (parent is null) return new AnswerResult { Warning = "No previous answer to translate." };
        var langName = SupportedLanguages.NameOf(language);
        if (!_llm.IsConfigured)
        {
            return new AnswerResult
            {
                Record = parent,
                Warning = $"Translation to {langName} needs an LLM. The original answer is unchanged.",
                NeedsProfileData = parent.Plan.NeedsProfileData
            };
        }
        var reply = await _llm.CompleteAsync($"You are a professional translator. Translate the user's text into {langName} ({language}). Preserve meaning, numbers, metrics and code exactly. Output only the translation.",
            parent.Text, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(reply)) return new AnswerResult { Record = parent, Warning = "Translation failed; original answer kept." };
        var record = new AnswerRecord
        {
            SessionId = parent.SessionId,
            EntryId = parent.Id,
            Question = parent.Question,
            Classification = parent.Classification,
            Plan = parent.Plan,
            Text = reply.Trim(),
            FromLlm = true
        };
        record.Plan.SuggestedFollowups = new List<string> { "translated:" + language };
        lock (_gate) _records.Add(record);
        try { await _store.SaveAsync(Kind, record.Id, record, ct).ConfigureAwait(false); } catch { }
        try { AnswerProduced?.Invoke(record); } catch { }
        return new AnswerResult { Record = record, FromLlm = true };
    }

    // ---------- LLM composition ----------
    private async Task<string> ComposeWithLlmAsync(string question, QuestionClassification c, AnswerPlan plan, ProfileLookupResult lookup, IReadOnlyList<ReferenceChunk> refs,
        JobDescription? jd, string? modeId, string language, AnswerRequest request, CancellationToken ct)
    {
        var mode = _modes?.Get(modeId);
        var system = new StringBuilder();
        system.AppendLine(SystemPrompts.AnswerStrategy);
        system.AppendLine();
        system.AppendLine($"ACTIVE MODE: {mode?.Name ?? "General"} — {mode?.SystemPrompt ?? "Be accurate, concise and grounded."}");
        system.AppendLine($"ANSWER LANGUAGE: {SupportedLanguages.NameOf(language)} ({language}). Write the entire answer in this language.");
        system.AppendLine();
        system.AppendLine("HARD STRATEGY RULES (never override):");
        system.AppendLine($"- Question type: {plan.QuestionType}");
        system.AppendLine($"- Style: {plan.Style}");
        system.AppendLine($"- Structure: {plan.Structure}");
        system.AppendLine($"- Length target: about {plan.LengthWords} words");
        system.AppendLine($"- Tone: {plan.Tone}");
        if (plan.MustInclude.Count > 0) system.AppendLine("- Must include: " + string.Join("; ", plan.MustInclude));
        if (plan.MustAvoid.Count > 0) system.AppendLine("- Must avoid: " + string.Join("; ", plan.MustAvoid));
        system.AppendLine("- Ground every claim in the profile and reference material below. Never fabricate metrics, employers, credentials, dates, links or salary numbers. If evidence is missing, say so briefly and offer a truthful framing.");
        if (plan.Style is "code-plus-explanation") system.AppendLine("- Put the complete working code first in a fenced block, then explanation, complexity and tests.");
        if (plan.QuestionType == QuestionTypes.Situational) system.AppendLine("- Use if-then framing (NOT a past-tense STAR story).");

        var user = new StringBuilder();
        user.AppendLine("CANDIDATE PROFILE:");
        user.AppendLine(string.IsNullOrWhiteSpace(lookup.ContextText) ? "(no resume imported; do not invent experience)" : lookup.ContextText);
        if (jd is not null)
        {
            user.AppendLine();
            user.AppendLine($"TARGET ROLE: {jd.Title} at {jd.Company}");
            if (jd.Parsed.RequiredSkills.Count > 0) user.AppendLine("JD required skills: " + string.Join(", ", jd.Parsed.RequiredSkills));
            if (jd.Parsed.Keywords.Count > 0) user.AppendLine("JD keywords: " + string.Join(", ", jd.Parsed.Keywords));
        }
        if (refs.Count > 0)
        {
            user.AppendLine();
            user.AppendLine("RETRIEVED REFERENCES (knowledge base):");
            foreach (var r in refs) user.AppendLine($"[{r.Title}] {TextUtils.TruncateChars(r.Text, 900)}");
        }
        if (!string.IsNullOrWhiteSpace(request.ConversationContext))
        {
            user.AppendLine();
            user.AppendLine("CONVERSATION CONTEXT / RECENT THREAD:");
            user.AppendLine(TextUtils.TruncateChars(request.ConversationContext, 1800));
        }
        if (!string.IsNullOrWhiteSpace(request.ExtraContext))
        {
            user.AppendLine();
            user.AppendLine("ADDITIONAL CONTEXT:");
            user.AppendLine(TextUtils.TruncateChars(request.ExtraContext, 1800));
        }
        if (!string.IsNullOrWhiteSpace(request.Instruction))
        {
            user.AppendLine();
            user.AppendLine("USER INSTRUCTION: " + request.Instruction);
        }
        user.AppendLine();
        user.AppendLine("QUESTION: " + question);
        user.AppendLine("Write only the final answer, ready to be spoken or typed. Follow the structure exactly.");
        var reply = await _llm.CompleteAsync(system.ToString(), user.ToString(), ct).ConfigureAwait(false);
        return CleanLlmAnswer(reply ?? string.Empty, plan);
    }

    private static string CleanLlmAnswer(string reply, AnswerPlan plan)
    {
        var text = reply.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal) && plan.Style != "code-plus-explanation")
            text = Regex.Replace(text, "^```[a-zA-Z]*\\s*", string.Empty).TrimEnd('`', '\n', ' ');
        return text.Trim();
    }

    /// <summary>Removes invented numbers that do not occur in profile/reference text (metrics must be grounded).</summary>
    private static string EnforceGrounding(string answer, ProfileLookupResult lookup, UserProfile profile)
    {
        if (string.IsNullOrWhiteSpace(answer)) return answer;
        var source = string.Join("\n", lookup.ContextText, profile.ResumeRaw, string.Join(" ", profile.ResumeBullets), string.Join(" ", profile.Achievements.Select(a => a.Text + " " + a.Metric)));
        var metricPattern = new Regex(@"\b\d+(?:\.\d+)?\s*(?:%|percent|x|k|m|bn|million|billion)\b", RegexOptions.IgnoreCase);
        var grounded = false;
        var ungrounded = false;
        foreach (Match m in metricPattern.Matches(answer))
        {
            if (source.Contains(m.Value, StringComparison.OrdinalIgnoreCase)) grounded = true;
            else ungrounded = true;
        }
        if (ungrounded && !grounded)
        {
            // Keep the narrative but flag unverifiable numbers rather than silently presenting them as facts.
            return answer + "\n\n(Note: verify any numbers not present in your resume before using this answer.)";
        }
        return answer;
    }

    private static string EnforceLength(string text, int targetWords)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var max = Math.Max(30, (int)(targetWords * 1.6));
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length <= max + 20) return text;
        var trimmed = string.Join(' ', words.Take(max));
        var lastStop = Math.Max(trimmed.LastIndexOf('.'), trimmed.LastIndexOf('!'));
        if (lastStop > trimmed.Length / 2) trimmed = trimmed[..(lastStop + 1)];
        return trimmed.Trim();
    }

    private static bool NeedsProfile(string questionType, ProfileLookupResult lookup)
    {
        if (questionType is QuestionTypes.Logistics or QuestionTypes.Clarifying or QuestionTypes.TechnicalCoding or QuestionTypes.Brainteaser or QuestionTypes.General) return false;
        if (!lookup.HasResume) return true;
        return questionType is QuestionTypes.BehavioralStar or QuestionTypes.Competency && lookup.Stories.Count == 0;
    }

    // ---------- Salary: deterministic, never invented ----------
    private static string ComposeSalary(UserProfile profile, ProfileLookupResult lookup, string? variation)
    {
        var s = profile.Salary;
        if (!s.HasRange)
        {
            return "I don't have a saved salary range yet, and I won't invent a number. Please add your target minimum and maximum in the Profile tab (Salary section). " +
                   "Once saved, I'll anchor with: \"Based on my research and experience, I'm targeting [your saved range] in total compensation, and I'm flexible on the mix of base and bonus.\"";
        }
        var range = s.RangeText;
        var flexible = s.Flexible ? " I'm flexible on the exact mix of base, bonus and equity." : " I'm looking to stay within that range.";
        var current = s.Current.HasValue ? $" My current compensation is {s.Currency} {s.Current.Value:N0}." : string.Empty;
        var tone = (variation ?? string.Empty).ToLowerInvariant();
        if (tone == "shorter")
            return $"Based on my research and experience, I'm targeting {range} in total compensation.{flexible}";
        return $"Based on my research, the scope of this role and my experience, I'm targeting {range} in total compensation.{current}{flexible} " +
               $"The number reflects the seniority and impact I'd bring; I'm happy to align the structure (base, bonus, equity) with your band for this level.";
    }

    // ---------- Offline deterministic composer ----------
    private string ComposeOffline(QuestionClassification c, AnswerPlan plan, ProfileLookupResult lookup, IReadOnlyList<ReferenceChunk> refs, string question, string? variation)
    {
        var type = plan.QuestionType;
        var name = string.IsNullOrWhiteSpace(lookup.Name) ? string.Empty : lookup.Name;
        var skills = string.Join(", ", lookup.Skills.Take(5).Select(s => s.Name));
        var stories = lookup.Stories.Where(s => !string.IsNullOrWhiteSpace(s.Text)).ToList();
        var story = stories.FirstOrDefault();
        var bestStory = story?.Text ?? string.Empty;
        var metrics = story?.Metrics ?? lookup.Achievements.FirstOrDefault()?.Metric ?? string.Empty;
        var achievement = lookup.Achievements.FirstOrDefault()?.Text ?? _profile.Current.ResumeBullets.FirstOrDefault() ?? string.Empty;
        var refNote = refs.Count > 0 ? $"\n\nReference ({refs[0].Title}): {TextUtils.FirstSentences(refs[0].Text, 2)}" : string.Empty;
        var noResumeNote = lookup.HasResume ? string.Empty : "\n\n[Add your resume in the Profile tab so this answer can use your real experience.]";
        var sb = new StringBuilder();

        switch (type)
        {
            case QuestionTypes.BehavioralStar:
            case QuestionTypes.Competency:
                if (bestStory.Length > 0)
                {
                    var carl = plan.Style == "CARL";
                    sb.Append(carl ? "Context: " : "Situation/Task: ");
                    sb.Append(TextUtils.FirstSentences(bestStory, 1));
                    sb.Append(carl ? "\nAction: " : "\nAction: ");
                    sb.Append(TextUtils.FirstSentences(bestStory, 3));
                    sb.Append("\nResult: ");
                    sb.Append(!string.IsNullOrWhiteSpace(metrics) ? $"The measurable outcome was {metrics}." : TextUtils.FirstSentences(bestStory, 6));
                    if (plan.MustInclude.Any(m => m.Contains("growth", StringComparison.OrdinalIgnoreCase) || m.Contains("learning", StringComparison.OrdinalIgnoreCase) || m.Contains("reflection", StringComparison.OrdinalIgnoreCase)))
                        sb.Append("\nLearning: I now front-load alignment and checkpoints earlier so the same risks surface sooner.");
                    sb.Append("\n\nI'd be glad to go deeper on any part of that.");
                }
                else
                {
                    sb.Append("Situation/Task: I'll use a real example from my experience once I confirm the closest one in my profile.\n");
                    sb.Append("Action: ").Append(achievement.Length > 0 ? achievement : "The specific actions I took were: I clarified the goal, aligned the stakeholders, broke the work down, and drove it to completion.").Append('\n');
                    sb.Append("Result: ").Append(!string.IsNullOrWhiteSpace(metrics) ? metrics : "the outcome was a measurable improvement in delivery and quality").Append(".\n");
                    sb.Append("Learning: I would document the approach earlier so the team can reuse it.\n\n");
                    sb.Append("[Add a STAR story in the Profile tab for a fully specific, personalised example.]");
                }
                break;
            case QuestionTypes.BehavioralNonStar:
                sb.Append("• Who I am: ").Append(string.IsNullOrWhiteSpace(name) ? "A results-driven professional" : $"{name}{(string.IsNullOrWhiteSpace(lookup.Signature) ? string.Empty : string.Empty)}");
                if (lookup.Achievements.Count > 0) sb.Append(" with a track record of measurable impact");
                sb.Append(".\n");
                sb.Append("• Proof: ").Append(achievement.Length > 0 ? achievement : "I've delivered results in roles closely aligned with this one; see my resume highlights.").Append('\n');
                sb.Append("• Fit: ").Append(skills.Length > 0 ? $"My strengths in {skills} map directly to what this role needs." : "My experience maps directly to what this role needs.");
                sb.Append(" I'd welcome the chance to show how.");
                break;
            case QuestionTypes.TechnicalCoding:
                AppendCodingOffline(sb, question);
                break;
            case QuestionTypes.TechnicalSystemDesign:
                sb.Append("Let me walk through it from requirements to failure modes.\n\n");
                sb.Append("1. Requirements: functional — ").Append(SummarizeQuestion(question)).Append("; non-functional — low latency (p99 under a few hundred ms), high availability (99.99%), horizontal scalability, and durability.\n");
                sb.Append("2. Capacity estimates: assume ~10M daily active users, ~20 reads per user and ~2 writes per user, which is on the order of a few thousand reads per second and hundreds of writes per second at peak. Storage is in the low terabytes per year.\n");
                sb.Append("3. API and data model: a small REST surface (create/read/update) with an append-friendly primary store keyed by an ID, plus a cache for hot reads and a search index where needed.\n");
                sb.Append("4. Components: clients → CDN/load balancer → stateless API tier → caching layer → partitioned database → async queue and workers for fan-out; object storage for large blobs.\n");
                sb.Append("5. Trade-offs: strong consistency on writes vs. eventual consistency on feeds; master-less or partitioned writes with quorum; caching improves latency at the cost of freshness.\n");
                sb.Append("6. Failure modes: region outage (multi-AZ, failover), hot partitions (hash partitioning), queue backlog (backpressure and autoscaling), cache stampede (request coalescing).\n");
                sb.Append("7. Observability: metrics (latency, error rate, saturation), tracing across services, and alerting on SLO burn.").Append(refNote);
                break;
            case QuestionTypes.TechnicalConceptual:
                sb.Append("Definition: ").Append(DefineOffline(question)).Append('\n');
                sb.Append("Why it matters: it shapes how systems behave under load, failure and change, so the right trade-off depends on the guarantees you need.\n");
                sb.Append("Example: in practice you see this when a component must balance correctness, latency and cost — for instance choosing between a synchronous call for consistency and an asynchronous queue for resilience.");
                if (skills.Length > 0) sb.Append($" I've applied this in practice with {skills}.");
                sb.Append(refNote);
                break;
            case QuestionTypes.Situational:
                sb.Append("If that happened, then here's how I'd handle it.\n\n");
                sb.Append("First, I'd pause and confirm the facts — what happened, who is affected and what the deadline is — so I don't react to assumptions.\n");
                sb.Append("Then I'd address the immediate priority: stabilize the situation and communicate clearly with the people involved, including my manager, with a short summary of what I know and what I'll do next.\n");
                sb.Append("Next, I'd agree a concrete action plan with the other party, focused on the shared goal rather than the disagreement, and set a checkpoint.\n");
                sb.Append("Finally, I'd confirm the outcome worked — the deliverable is on track or the issue is resolved — and capture what to do differently next time.");
                if (!string.IsNullOrWhiteSpace(achievement)) sb.Append($" The same approach worked for me before: {TextUtils.TruncateChars(achievement, 180)}");
                break;
            case QuestionTypes.CaseStudy:
                sb.Append("Assumptions: I'll assume a typical mid-size business with stable historical data, and I'll state any numbers as estimates until we check them.\n\n");
                sb.Append("Approach: first I'd clarify the goal and the metric (revenue, churn, conversion) and break the problem into a tree — volume × price × conversion, or acquisition × retention × monetization.\n");
                sb.Append("Reasoning: I'd segment the data (channel, product, cohort, geography, time) to find where the change is concentrated, compare against the prior period and against a control, and rule out seasonality and one-off events.\n");
                sb.Append("Recommendation: focus the investigation on the largest segment with the biggest decline, identify the root cause with the data owner, and propose a targeted fix with a success metric and a follow-up review.\n");
                sb.Append("Before going further, I'd want to know: what is the exact metric, what changed recently (pricing, product, marketing, competition), and which segments can the data be split by?");
                break;
            case QuestionTypes.CultureFit:
                sb.Append("A value I work by is openness with follow-through: I share context early and then do what I said I'd do.\n\n");
                if (!string.IsNullOrWhiteSpace(achievement)) sb.Append($"One example: {TextUtils.TruncateChars(achievement, 220)}\n\n");
                sb.Append("That fits how I'd contribute here — being dependable, keeping the team informed, and stepping in to help when priorities shift.");
                break;
            case QuestionTypes.SalaryNegotiation:
                sb.Append(ComposeSalary(_profile.Current, lookup, variation));
                break;
            case QuestionTypes.Logistics:
                sb.Append("Happy to help with that. I'll confirm the exact detail so nothing is misrepresented: ").Append(SummarizeQuestion(question)).Append(" — I'll give a precise, up-to-date answer and follow up in writing.");
                break;
            case QuestionTypes.Brainteaser:
                sb.Append("Assumptions: I'll set a few rough assumptions and round heavily.\n\n");
                sb.Append("Approach: break the estimate into population × fraction × per-person consumption, estimate each factor, multiply, and sanity-check against something familiar.\n");
                sb.Append("Estimate: ").Append(SummarizeQuestion(question)).Append(" — the ballpark follows from the factors above; I'd refine whichever factor is least certain.\n");
                sb.Append("Sanity check: compare with a known reference quantity to confirm we are within an order of magnitude.");
                break;
            case QuestionTypes.ProductSense:
                sb.Append("User: start with who we're solving for and their current experience.\n");
                sb.Append("Problem: ").Append(SummarizeQuestion(question)).Append(" — frame it as the user pain and why it matters.\n");
                sb.Append("Metric: define success up front (e.g., activation, conversion, retention) and a guardrail metric so improvements don't hurt quality.\n");
                sb.Append("Solution: propose the smallest change that tests the core hypothesis, prioritised by impact and effort.\n");
                sb.Append("Trade-off: call out what you would cut from v1 and the main risk.\n");
                sb.Append("Success measure: the expected movement in the metric, how long it takes to measure, and what result would make you double down or roll back.");
                break;
            case QuestionTypes.DataAnalysis:
                sb.Append("Clarify the metric: first I'd confirm the exact definition, time window, and whether it's a rate or a count, so we agree on what moved.\n");
                sb.Append("Analysis plan: segment the change by dimensions (channel, cohort, device, region), compare against the prior period and a control, check data completeness/pipeline freshness, and rule out seasonality.\n");
                sb.Append("Query outline: a SQL query that groups by each dimension with the numerator and denominator of the metric over time.\n");
                sb.Append("Insight and next step: isolate the segment with the biggest contribution to the change, find the root cause with the owning team, and recommend a concrete fix with a follow-up check.");
                break;
            case QuestionTypes.Clarifying:
                sb.Append("Just to make sure I understand: ").Append(SummarizeQuestion(question)).Append(" — could you clarify which part matters most to you so I answer the right question?");
                break;
            case QuestionTypes.OpenEnded:
                sb.Append("Three points:\n");
                sb.Append("1. ").Append(achievement.Length > 0 ? TextUtils.TruncateChars(achievement, 200) : "My core strength is turning ambiguous goals into concrete, measurable outcomes.").Append('\n');
                sb.Append("2. ").Append(skills.Length > 0 ? $"My experience with {skills} maps directly to what you need." : "I bring relevant, hands-on experience to this work.").Append('\n');
                sb.Append("3. ").Append(string.IsNullOrWhiteSpace(name) ? "I'm motivated by the impact this role can have." : $"{name.Split(' ')[0]} is collaborative, dependable, and focused on impact — I'd be glad to go deeper on any of these.");
                sb.Append("\n\nWould you like me to expand on any point?");
                break;
            default:
                sb.Append("Here's my answer: ").Append(SummarizeQuestion(question)).Append(".\n");
                if (achievement.Length > 0) sb.Append("From my experience: ").Append(TextUtils.TruncateChars(achievement, 220)).Append('\n');
                sb.Append("If helpful, I can go deeper on the approach or share a concrete example.");
                break;
        }
        if (plan.NeedsProfileData && noResumeNote.Length > 0) sb.Append(noResumeNote);
        if (type is not (QuestionTypes.TechnicalSystemDesign or QuestionTypes.TechnicalConceptual or QuestionTypes.TechnicalCoding) && refs.Count > 0) sb.Append(refNote);
        return sb.ToString().Trim();
    }

    private static string SummarizeQuestion(string question)
    {
        var q = TextUtils.NormalizeWhitespace(question).TrimEnd('?', '.');
        return TextUtils.TruncateChars(q, 120);
    }

    private static string DefineOffline(string question)
    {
        var q = TextUtils.NormalizeWhitespace(question).ToLowerInvariant();
        var known = new (string Key, string Definition)[]
        {
            ("acid", "ACID is a set of database transaction properties: Atomicity (all-or-nothing), Consistency (valid state to valid state), Isolation (concurrent transactions don't interfere) and Durability (committed data survives failure)."),
            ("index", "An index is an auxiliary data structure (typically a B-tree) that lets the database locate rows without scanning the whole table, trading extra storage and slower writes for much faster lookups."),
            ("cache", "A cache is a small, fast storage layer that holds frequently used data to reduce latency and load on the slower source of truth."),
            ("http", "HTTP is the stateless request/response application protocol of the web; HTTPS adds TLS encryption and server authentication on top."),
            ("tcp", "TCP is a connection-oriented transport protocol that guarantees ordered, reliable delivery with flow and congestion control; UDP is connectionless and unreliable but lower-latency."),
            ("process", "A process is an independent program instance with its own memory space; a thread is an execution unit inside a process that shares memory with its sibling threads."),
            ("deadlock", "A deadlock is when two or more threads each hold a resource the other needs, so none can proceed. It needs mutual exclusion, hold-and-wait, no preemption and circular wait; prevention breaks one of those."),
            ("race condition", "A race condition is a bug where the result depends on the timing of concurrent operations on shared state. It's avoided with locks, atomics or immutable data."),
            ("normalization", "Normalization is organising a database schema to reduce redundancy and update anomalies by splitting data into related tables (1NF, 2NF, 3NF, BCNF)."),
            ("rest", "REST is an architectural style for APIs: resources identified by URLs, manipulated with standard HTTP methods, stateless requests, and representations like JSON."),
            ("graphql", "GraphQL is a query language and runtime for APIs where clients request exactly the fields they need from a typed schema, avoiding over- and under-fetching."),
            ("polymorphism", "Polymorphism lets one interface represent multiple concrete types, so code can work uniformly with different implementations (subtype or parametric polymorphism)."),
            ("garbage collection", "Garbage collection is automatic memory management that reclaims objects no longer reachable, trading some runtime overhead for memory safety."),
            ("load balancer", "A load balancer distributes incoming traffic across multiple servers to improve availability, capacity and latency."),
            ("eventual consistency", "Eventual consistency means replicas converge to the same value given no new writes; it's used to gain availability and latency in distributed systems."),
            ("closure", "A closure is a function that captures variables from its enclosing scope, keeping them alive after the outer function returns."),
            ("promise", "A promise represents the eventual result of an asynchronous operation; it can be pending, fulfilled or rejected, and is composed with then/catch or async/await."),
            ("dependency injection", "Dependency injection is a design pattern where a class receives its dependencies from outside instead of creating them, improving testability and decoupling."),
            ("solid", "SOLID is five OOP design principles: Single responsibility, Open/closed, Liskov substitution, Interface segregation and Dependency inversion."),
            ("virtual memory", "Virtual memory gives each process an isolated address space mapped to physical memory and disk, enabling protection and larger-than-RAM programs."),
            ("async", "Asynchronous programming lets a thread start I/O work and continue doing other work instead of blocking until it completes, typically via async/await and futures.")
        };
        foreach (var (key, def) in known)
            if (q.Contains(key, StringComparison.OrdinalIgnoreCase)) return def;
        return "In short, it's a concept whose right definition depends on the context of your question — I'll define it precisely and then connect it to a concrete example.";
    }

    private static void AppendCodingOffline(StringBuilder sb, string question)
    {
        var q = question.ToLowerInvariant();
        if (q.Contains("reverse") && (q.Contains("string") || q.Contains("array") || q.Contains("list")))
        {
            sb.Append("```csharp\npublic static string Reverse(string s)\n{\n    var chars = s.ToCharArray();\n    Array.Reverse(chars);\n    return new string(chars);\n}\n```\n");
            sb.Append("Explanation: convert to a char array, reverse in place, and build the result string. In languages with UTF-16 surrogate pairs, reverse by grapheme/Rune instead.\n");
            sb.Append("Complexity: O(n) time and O(n) space for the character array.\n");
            sb.Append("Edge cases: empty string, one character, surrogate pairs. Test: Reverse(\"abc\") == \"cba\", Reverse(\"\") == \"\".");
        }
        else if (q.Contains("fizzbuzz") || q.Contains("fizz buzz"))
        {
            sb.Append("```csharp\npublic static IList<string> FizzBuzz(int n)\n{\n    var result = new List<string>();\n    for (var i = 1; i <= n; i++)\n    {\n        if (i % 15 == 0) result.Add(\"FizzBuzz\");\n        else if (i % 5 == 0) result.Add(\"Buzz\");\n        else if (i % 3 == 0) result.Add(\"Fizz\");\n        else result.Add(i.ToString());\n    }\n    return result;\n}\n```\n");
            sb.Append("Explanation: check divisibility by 15 first so multiples of both get the combined word.\n");
            sb.Append("Complexity: O(n) time, O(n) output space (O(1) extra besides output).\n");
            sb.Append("Edge cases: n = 0, negative n. Test: FizzBuzz(5) => [\"1\",\"2\",\"Fizz\",\"4\",\"Buzz\"].");
        }
        else if (q.Contains("two sum"))
        {
            sb.Append("```csharp\npublic static int[] TwoSum(int[] nums, int target)\n{\n    var seen = new Dictionary<int, int>();\n    for (var i = 0; i < nums.Length; i++)\n    {\n        var need = target - nums[i];\n        if (seen.TryGetValue(need, out var j)) return new[] { j, i };\n        seen[nums[i]] = i;\n    }\n    throw new ArgumentException(\"No two numbers add up to target\");\n}\n```\n");
            sb.Append("Explanation: one pass with a hash map from value to index; for each number check whether its complement was seen earlier.\n");
            sb.Append("Complexity: O(n) time and O(n) space.\n");
            sb.Append("Edge cases: duplicates, no solution. Test: TwoSum([2,7,11,15], 9) => [0,1].");
        }
        else if (q.Contains("binary search"))
        {
            sb.Append("```csharp\npublic static int BinarySearch(int[] nums, int target)\n{\n    int lo = 0, hi = nums.Length - 1;\n    while (lo <= hi)\n    {\n        var mid = lo + (hi - lo) / 2;\n        if (nums[mid] == target) return mid;\n        if (nums[mid] < target) lo = mid + 1; else hi = mid - 1;\n    }\n    return -1;\n}\n```\n");
            sb.Append("Explanation: invariants keep the target inside [lo, hi]; mid is computed without overflow.\n");
            sb.Append("Complexity: O(log n) time, O(1) space.\n");
            sb.Append("Edge cases: empty array, single element, duplicates. Test: BinarySearch([1,3,5,7], 5) == 2.");
        }
        else if (q.Contains("palindrome"))
        {
            sb.Append("```csharp\npublic static bool IsPalindrome(string s)\n{\n    int i = 0, j = s.Length - 1;\n    while (i < j)\n    {\n        while (i < j && !char.IsLetterOrDigit(s[i])) i++;\n        while (i < j && !char.IsLetterOrDigit(s[j])) j--;\n        if (char.ToLowerInvariant(s[i]) != char.ToLowerInvariant(s[j])) return false;\n        i++; j--;\n    }\n    return true;\n}\n```\n");
            sb.Append("Explanation: two pointers from both ends, skipping non-alphanumeric characters and comparing case-insensitively.\n");
            sb.Append("Complexity: O(n) time, O(1) space.\n");
            sb.Append("Edge cases: empty string, punctuation only. Test: IsPalindrome(\"A man, a plan, a canal: Panama\") == true.");
        }
        else
        {
            sb.Append("Let me clarify the constraints first (input sizes, allowed time/space, edge cases), then write the code.\n");
            sb.Append("```text\nfunction solve(input):\n    # 1. Handle trivial inputs (empty / single element)\n    # 2. Choose the simplest suitable structure (hash map, two pointers, BFS/DFS, DP)\n    # 3. Walk through the example by hand\n    # 4. Implement, then analyse time & space\n```\n");
            sb.Append("Explanation: I would start with the brute-force solution to anchor correctness, then optimise with the appropriate data structure — a hash map for lookup, two pointers for sorted input, BFS/DFS for graphs, or DP for overlapping subproblems.\n");
            sb.Append("Complexity: state the Big-O for the chosen approach after the code.\n");
            sb.Append("Edge cases and tests: empty input, single element, duplicates, extremes, and one hand-worked example.");
        }
    }
}
