using System.Text;
using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Real-time copilot intelligence: keyword/objection/question extraction from the live transcript plus
/// on-demand actions ("what should I say next", follow-up questions, fact-check, recap, who am I talking to).
/// The LLM is optional; deterministic heuristics keep the feature useful offline.
/// </summary>
public sealed class LiveInsightsService : IDisposable
{
    private static readonly string[] Keywords =
    {
        "pricing", "price", "cost", "budget", "discount", "contract", "renewal", "timeline", "deadline", "roadmap",
        "competitor", "competition", "integration", "security", "compliance", "soc 2", "gdpr", "hipaa", "sla", "uptime",
        "migration", "onboarding", "implementation", "roi", "churn", "retention", "expansion", "revenue", "pipeline",
        "headcount", "hiring", "equity", "salary", "compensation", "offer", "start date", "notice period", "visa",
        "system design", "scalability", "latency", "database", "trade-off", "decision", "next steps", "decision maker",
        "budget approval", "stakeholder", "procurement", "legal", "sign-off", "pilot", "trial", "demo", "proposal"
    };

    private static readonly Regex Objection = new(@"\b(too expensive|can'?t afford|not sure|concern|worried|worry|problem is|issue is|but we already|we use|competitor|cheaper|risky|no budget|not a priority|why should we|doesn'?t work)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QuestionForm = new(@"\?$|^(what|why|how|when|where|who|which|can|could|would|will|do|does|did|is|are|should|have you)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NamePattern = new(@"\b(?:my name is|i'?m|this is|i am)\s+([A-Z][a-zA-Z'\-]{1,20})(?:\s+([A-Z][a-zA-Z'\-]{1,20}))?", RegexOptions.Compiled);

    private readonly ILlmClient _llm;
    private readonly TranscriptionService _transcription;
    private readonly IScreenCaptureService _screen;
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private readonly List<DynamicInsight> _insights = new();
    private readonly object _gate = new();
    private bool _subscribed;

    public event Action<DynamicInsight>? InsightAdded;

    public bool SmartModeEnabled { get; set; }
    public IReadOnlyList<DynamicInsight> CurrentInsights { get { lock (_gate) return _insights.ToList(); } }

    public LiveInsightsService(ILlmClient llm, TranscriptionService transcription, IScreenCaptureService screen, SettingsService settings, IAppLogger logger)
    {
        _llm = llm;
        _transcription = transcription;
        _screen = screen;
        _settings = settings;
        _logger = logger;
    }

    public void Attach()
    {
        if (_subscribed) return;
        _transcription.EntryAdded += OnEntry;
        _subscribed = true;
    }

    public void Detach()
    {
        if (!_subscribed) return;
        _transcription.EntryAdded -= OnEntry;
        _subscribed = false;
    }

    public void OnEntry(TranscriptionEntry entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.Text)) return;
        var text = entry.Text.Trim();
        var lower = text.ToLowerInvariant();
        Add(new DynamicInsight { Kind = "transcript", Text = text, Score = 0.1 });

        if (QuestionForm.IsMatch(text) || text.Contains('?'))
            Add(new DynamicInsight { Kind = "question", Text = text, Score = entry.Speaker == "them" ? 0.9 : 0.6 });

        if (Objection.IsMatch(text))
            Add(new DynamicInsight { Kind = "objection", Text = text, Score = 0.85 });

        foreach (var keyword in Keywords)
        {
            if (!Regex.IsMatch(lower, $@"(?<![a-z]){Regex.Escape(keyword)}(?![a-z])")) continue;
            Add(new DynamicInsight { Kind = "keyword", Text = keyword, Score = 0.7 });
        }
        foreach (Match m in NamePattern.Matches(text))
        {
            var name = (m.Groups[1].Value + " " + m.Groups[2].Value).Trim();
            Add(new DynamicInsight { Kind = "name", Text = name, Score = 0.9 });
        }
    }

    private void Add(DynamicInsight insight)
    {
        bool added;
        lock (_gate)
        {
            if (_insights.Any(i => i.Kind == insight.Kind && i.Text.Equals(insight.Text, StringComparison.OrdinalIgnoreCase))) return;
            _insights.Add(insight);
            if (_insights.Count > 60) _insights.RemoveRange(0, 15);
            added = true;
        }
        if (added && insight.Kind != "transcript")
        {
            try { InsightAdded?.Invoke(insight); } catch { }
        }
    }

    public void Clear()
    {
        lock (_gate) _insights.Clear();
    }

    public void RegisterInsight(string kind, string text, double score = 0.8)
    {
        var insight = new DynamicInsight { Kind = kind, Text = text, Score = score };
        bool added;
        lock (_gate)
        {
            added = !_insights.Any(i => i.Kind == kind && i.Text.Equals(text, StringComparison.OrdinalIgnoreCase));
            if (added)
            {
                _insights.Add(insight);
                if (_insights.Count > 60) _insights.RemoveRange(0, 15);
            }
        }
        if (added) { try { InsightAdded?.Invoke(insight); } catch { } }
    }

    private string TranscriptTail(int entries = 16)
    {
        var all = _transcription.CurrentEntries;
        if (all.Count == 0) all = _transcription.GetEntriesAsync("latest").GetAwaiter().GetResult();
        return string.Join("\n", all.TakeLast(entries).Select(e => $"{(e.Speaker == "you" ? "You" : "Them")}: {e.Text}"));
    }

    public async Task<string> GenerateActionAsync(string action, string context = "both", CancellationToken ct = default)
    {
        var act = (action ?? string.Empty).Trim().ToLowerInvariant();
        string result;
        switch (act)
        {
            case "what_should_i_say_next":
            case "what_should_i_say":
                result = await WhatShouldISayNextAsync(ct).ConfigureAwait(false);
                break;
            case "follow_up_questions":
            case "follow_up":
                result = await FollowUpQuestionsAsync(ct).ConfigureAwait(false);
                break;
            case "fact_check":
            case "fact-check":
                result = await FactCheckAsync(ct).ConfigureAwait(false);
                break;
            case "who_am_i_talking_to":
                result = await WhoAmITalkingToAsync(ct).ConfigureAwait(false);
                break;
            case "recap":
            case "summarise":
            case "summarize":
                result = await RecapAsync(ct).ConfigureAwait(false);
                break;
            default:
                result = await WhatShouldISayNextAsync(ct).ConfigureAwait(false);
                break;
        }
        RegisterInsight(act.StartsWith("follow") ? "followup" : "answer", TextUtils.TruncateChars(result, 200), 0.85);
        return result;
    }

    private async Task<string> ContextAsync(string context, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (context is "both" or "transcript") sb.AppendLine("LIVE TRANSCRIPT:\n" + TranscriptTail());
        if (context is "both" or "screen")
        {
            try
            {
                var state = await _screen.GetStateAsync(true, ct).ConfigureAwait(false);
                sb.AppendLine($"\nACTIVE SCREEN: {state.ActiveWindowTitle} ({state.ProcessName}) {state.Url}");
                sb.AppendLine("SCREEN TEXT: " + TextUtils.TruncateChars(state.VisibleText, 1800));
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        return sb.ToString();
    }

    private async Task<string> AskLlmAsync(string system, string user, CancellationToken ct)
    {
        if (!_llm.IsConfigured) return string.Empty;
        var reply = await _llm.CompleteAsync(system, user, ct).ConfigureAwait(false);
        return reply?.Trim() ?? string.Empty;
    }

    public async Task<string> WhatShouldISayNextAsync(CancellationToken ct = default)
    {
        var context = await ContextAsync("both", ct).ConfigureAwait(false);
        var llm = await AskLlmAsync(
            "You are an elite live conversation copilot. Suggest the single best next response the user should say now. Be concise (2–3 sentences), natural, and grounded only in the provided transcript and screen. If asked for facts you cannot verify, suggest a clarifying question instead.",
            context + "\n\nWhat should I say next?", ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(llm)) return llm;
        var last = _transcription.CurrentEntries.LastOrDefault(e => e.Speaker == "them");
        if (last is null) return "No conversation captured yet. Start the session and listen for the other person's question, then ask again.";
        if (last.Text.Contains('?'))
            return $"Acknowledge the question, answer the core point in one sentence, then add one concrete example: \"{TextUtils.TruncateChars(last.Text.TrimEnd('?'), 90)}? — here's how I'd approach that...\"";
        return "Build on their last point: acknowledge it (\"That's a fair point about …\"), add one relevant fact or example from your experience, then ask a follow-up question to keep the dialogue moving.";
    }

    public async Task<string> FollowUpQuestionsAsync(CancellationToken ct = default)
    {
        var context = await ContextAsync("transcript", ct).ConfigureAwait(false);
        var llm = await AskLlmAsync(
            "You are a conversation strategist. Suggest 3–5 high-value follow-up questions the user should ask next, based only on the transcript. Return one question per line, no numbering.",
            context + "\n\nSuggest follow-up questions.", ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(llm)) return llm;
        var keywords = CurrentInsights.Where(i => i.Kind is "keyword" or "objection").Select(i => i.Text).Distinct().Take(3).ToList();
        var questions = new List<string>();
        foreach (var k in keywords) questions.Add($"Can you walk me through how {k} is handled today and where the biggest gap is?");
        questions.Add("What would a successful outcome look like for you in the next 30–60 days?");
        questions.Add("Who else is involved in the decision, and what are their priorities?");
        questions.Add("What are the next steps from your side, and what timeline are you working toward?");
        return string.Join("\n", questions.Take(4));
    }

    public async Task<string> FactCheckAsync(CancellationToken ct = default)
    {
        var context = await ContextAsync("transcript", ct).ConfigureAwait(false);
        var llm = await AskLlmAsync(
            "You are a careful fact-checker. Review the transcript for factual claims, numbers, dates and commitments. For each, say whether it is verifiable from the provided context, needs verification, or is likely incorrect. Never invent sources. Keep it under 120 words.",
            context + "\n\nFact-check the claims above.", ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(llm)) return llm;
        var claims = _transcription.CurrentEntries.Select(e => e.Text)
            .Where(t => Regex.IsMatch(t, @"\b\d+(?:\.\d+)?\s*(%|percent|x|k|m|million|billion|years?|months?|weeks?)\b|\$\d", RegexOptions.IgnoreCase))
            .TakeLast(3).ToList();
        if (claims.Count == 0) return "No numeric or verifiable claims found in the recent transcript. (No LLM configured — offline fact-check only flags claims that need verification.)";
        return "No LLM configured — these claims contain specifics you should double-check before repeating:\n- " + string.Join("\n- ", claims.Select(c => TextUtils.TruncateChars(c, 160)));
    }

    public async Task<string> WhoAmITalkingToAsync(CancellationToken ct = default)
    {
        var names = CurrentInsights.Where(i => i.Kind == "name").Select(i => i.Text).Distinct().ToList();
        string window = string.Empty;
        try
        {
            var state = await _screen.GetStateAsync(false, ct).ConfigureAwait(false);
            window = $"{state.ActiveWindowTitle} ({state.ProcessName})";
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        var context = await ContextAsync("both", ct).ConfigureAwait(false);
        var llm = await AskLlmAsync(
            "Identify who the user is talking to using only the transcript and screen. Give the name if stated, their likely role/company if inferable, and the topic. Under 60 words. Say clearly if unknown.",
            context + $"\n\nActive window: {window}\nNames detected: {string.Join(", ", names)}", ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(llm)) return llm;
        if (names.Count > 0) return $"You appear to be talking to {string.Join(" / ", names)}. Active window: {(string.IsNullOrWhiteSpace(window) ? "unknown" : window)}.";
        return $"I can't identify the other party from the transcript yet. Active window: {(string.IsNullOrWhiteSpace(window) ? "unknown" : window)}. Configure an LLM for deeper identification.";
    }

    public async Task<string> RecapAsync(CancellationToken ct = default)
    {
        var entries = _transcription.CurrentEntries;
        var transcript = _transcription.BuildTranscriptText(entries);
        if (string.IsNullOrWhiteSpace(transcript)) return "No transcript captured yet.";
        var llm = await AskLlmAsync(
            "Summarise the meeting so far: key points, decisions, open questions and action items. Use short bullets. Only use facts from the transcript.",
            "TRANSCRIPT:\n" + TextUtils.TruncateChars(transcript, 7000), ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(llm)) return llm;
        var sb = new StringBuilder("Recap (offline extractive):\n");
        var sentences = entries.SelectMany(e => TextUtils.Sentences(e.Text)).ToList();
        foreach (var s in sentences.Where(s => QuestionForm.IsMatch(s)).TakeLast(3)) sb.AppendLine("• Question: " + s);
        foreach (var s in sentences.Where(s => Regex.IsMatch(s, @"\b(will|going to|need to|action|follow up|by (monday|tuesday|wednesday|thursday|friday)|next step|decided|agree)\b", RegexOptions.IgnoreCase)).TakeLast(4)) sb.AppendLine("• " + s);
        if (sb.ToString().Trim() == "Recap (offline extractive):") sb.AppendLine("• " + TextUtils.TruncateChars(transcript, 700));
        return sb.ToString().Trim();
    }

    public void Dispose() => Detach();
}
