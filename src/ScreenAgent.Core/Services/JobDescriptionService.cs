using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Job descriptions: import/paste, parse requirements and keywords, score the match against the
/// candidate profile, find evidence gaps, build a prep plan and research the company. Encrypted at rest.
/// </summary>
public sealed class JobDescriptionService
{
    private const string Kind = "job_description";
    private static readonly string[] KnownSkills =
    {
        "C#", ".NET", "ASP.NET", "Python", "Java", "JavaScript", "TypeScript", "React", "Angular", "Vue", "Node.js", "Go", "Golang", "Rust", "C++",
        "SQL", "PostgreSQL", "MySQL", "SQL Server", "MongoDB", "Redis", "Docker", "Kubernetes", "AWS", "Azure", "GCP", "Terraform", "Kafka",
        "RabbitMQ", "GraphQL", "REST", "gRPC", "Microservices", "Distributed Systems", "System Design", "CI/CD", "Git", "Linux", "WPF",
        "Machine Learning", "Data Analysis", "Excel", "Tableau", "Power BI", "Salesforce", "Agile", "Scrum", "Leadership", "Communication",
        "Project Management", "Product Management", "Customer Success", "Negotiation", "Django", "Flask", "Spring Boot", "Express", "Spark",
        "Airflow", "Snowflake", "dbt", "Databricks", "TensorFlow", "PyTorch", "LLM", "RAG", "Prompt Engineering", "Figma", "Jira", "Confluence"
    };

    private readonly ILlmClient _llm;
    private readonly ProfileService _profile;
    private readonly KnowledgeBaseService _kb;
    private readonly DocumentStore _store;
    private readonly IAppLogger _logger;
    private readonly List<JobDescription> _jds = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public event Action? Changed;

    public JobDescriptionService(ILlmClient llm, ProfileService profile, KnowledgeBaseService kb, DocumentStore store, IAppLogger logger)
    {
        _llm = llm;
        _profile = profile;
        _kb = kb;
        _store = store;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            _jds.AddRange((await _store.ListAsync<JobDescription>(Kind, ct).ConfigureAwait(false)).OrderByDescending(j => j.SavedAtUtc));
            _initialized = true;
        }
        finally { _initGate.Release(); }
    }

    public IReadOnlyList<JobDescription> List() => _jds.OrderByDescending(j => j.IsTarget).ThenByDescending(j => j.SavedAtUtc).ToList();

    public JobDescription? Get(string? idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias)) return null;
        var id = idOrAlias.Trim();
        if (id.Equals("target", StringComparison.OrdinalIgnoreCase)) return _jds.FirstOrDefault(j => j.IsTarget) ?? _jds.OrderByDescending(j => j.SavedAtUtc).FirstOrDefault();
        if (id.Equals("latest", StringComparison.OrdinalIgnoreCase) || id.Equals("last", StringComparison.OrdinalIgnoreCase)) return _jds.OrderByDescending(j => j.SavedAtUtc).FirstOrDefault();
        return _jds.FirstOrDefault(j => j.Id == id) ?? _jds.FirstOrDefault(j => j.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<JobDescription?> GetTargetAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        return Get("target");
    }

    private async Task SaveAsync(JobDescription jd, CancellationToken ct)
    {
        var idx = _jds.FindIndex(j => j.Id == jd.Id);
        if (idx >= 0) _jds[idx] = jd; else _jds.Add(jd);
        await _store.SaveAsync(Kind, jd.Id, jd, ct).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task<JobDescription> CreateAsync(string? title, string? company, string rawText, string? source = "manual", string? url = "", CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        rawText ??= string.Empty;
        var jd = new JobDescription
        {
            Title = string.IsNullOrWhiteSpace(title) ? GuessTitle(rawText) : title!.Trim(),
            Company = string.IsNullOrWhiteSpace(company) ? GuessCompany(rawText) : company!.Trim(),
            RawText = rawText.Trim(),
            Source = string.IsNullOrWhiteSpace(source) ? "manual" : source!,
            Url = url ?? string.Empty
        };
        await SaveAsync(jd, ct).ConfigureAwait(false);
        _logger.Log("INFO", $"JD created: {jd.Title}{(string.IsNullOrWhiteSpace(jd.Company) ? string.Empty : " @ " + jd.Company)} ({TextUtils.WordCount(rawText)} words).");
        return jd;
    }

    public async Task<JobDescription> ImportAsync(string path, string? source = "file", CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Job description file not found.", path);
        var text = await DocumentTextExtractor.ExtractAsync(path, ct).ConfigureAwait(false);
        var jd = await CreateAsync(null, null, text, source ?? "file", string.Empty, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(jd.Title) || jd.Title.StartsWith("Untitled", StringComparison.OrdinalIgnoreCase)) jd.Title = Path.GetFileNameWithoutExtension(path);
        await ParseAsync(jd.Id, ct).ConfigureAwait(false);
        return jd;
    }

    public async Task<JobDescription> ParseAsync(string? jdId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var jd = Get(jdId) ?? throw new InvalidOperationException("No job description found. Create or import one first.");
        var profile = await _profile.GetAsync(ct).ConfigureAwait(false);
        var parsed = ParseRules(jd.RawText);
        if (_llm.IsConfigured && jd.RawText.Length > 80)
        {
            try
            {
                const string system = "You extract structured data from job descriptions. Return strict JSON only: {\"requiredSkills\":[],\"niceToHaveSkills\":[],\"responsibilities\":[],\"qualifications\":[],\"keywords\":[],\"seniority\":\"junior|mid|senior|staff|lead\",\"teamSize\":\"\",\"interviewProcessHints\":[]}. Only use skills/terms actually present in the text.";
                var reply = await _llm.CompleteAsync(system, "JOB DESCRIPTION:\n" + TextUtils.TruncateChars(jd.RawText, 8000), ct).ConfigureAwait(false);
                var obj = LlmJson.TryParseObject(reply);
                if (obj is not null)
                {
                    parsed.RequiredSkills = Merge(ReadList(obj["requiredSkills"]), parsed.RequiredSkills).Take(25).ToList();
                    parsed.NiceToHaveSkills = Merge(ReadList(obj["niceToHaveSkills"]), parsed.NiceToHaveSkills).Take(20).ToList();
                    parsed.Responsibilities = ReadList(obj["responsibilities"]).Take(12).ToList() is { Count: > 0 } r ? r : parsed.Responsibilities;
                    parsed.Qualifications = ReadList(obj["qualifications"]).Take(12).ToList() is { Count: > 0 } q ? q : parsed.Qualifications;
                    parsed.Keywords = Merge(ReadList(obj["keywords"]), parsed.Keywords).Take(20).ToList();
                    var seniority = obj["seniority"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(seniority) && seniority is "junior" or "mid" or "senior" or "staff" or "lead") parsed.Seniority = seniority!;
                    if (!string.IsNullOrWhiteSpace(obj["teamSize"]?.ToString())) parsed.TeamSize = obj["teamSize"]!.ToString();
                    parsed.InterviewProcessHints = Merge(ReadList(obj["interviewProcessHints"]), parsed.InterviewProcessHints).Take(8).ToList();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logger.Log("WARN", "LLM JD parsing failed; rule parsing kept", ex); }
        }
        jd.Parsed = parsed;
        jd.ParsedAtUtc = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(jd.Title) || jd.Title.StartsWith("Untitled", StringComparison.OrdinalIgnoreCase)) jd.Title = GuessTitle(jd.RawText);
        if (string.IsNullOrWhiteSpace(jd.Company)) jd.Company = GuessCompany(jd.RawText);
        jd.MatchScore = ComputeMatch(parsed, profile);
        jd.SkillGaps = ComputeGaps(parsed, profile);
        await SaveAsync(jd, ct).ConfigureAwait(false);
        _logger.Log("INFO", $"JD parsed: {jd.Title} — {parsed.RequiredSkills.Count} required skills, match {jd.MatchScore:P0}.");
        return jd;
    }

    public async Task<JobDescription> MatchScoreAsync(string? jdId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var jd = Get(jdId) ?? throw new InvalidOperationException("No job description found.");
        if (jd.ParsedAtUtc is null) return await ParseAsync(jd.Id, ct).ConfigureAwait(false);
        jd.MatchScore = ComputeMatch(jd.Parsed, await _profile.GetAsync(ct).ConfigureAwait(false));
        await SaveAsync(jd, ct).ConfigureAwait(false);
        return jd;
    }

    public async Task<IReadOnlyList<SkillGap>> SkillGapsAsync(string? jdId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var jd = Get(jdId) ?? throw new InvalidOperationException("No job description found.");
        if (jd.ParsedAtUtc is null) jd = await ParseAsync(jd.Id, ct).ConfigureAwait(false);
        jd.SkillGaps = ComputeGaps(jd.Parsed, await _profile.GetAsync(ct).ConfigureAwait(false));
        await SaveAsync(jd, ct).ConfigureAwait(false);
        return jd.SkillGaps;
    }

    public async Task<IReadOnlyList<string>> PrepPlanAsync(string? jdId, int daysUntilInterview = 3, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var jd = Get(jdId) ?? throw new InvalidOperationException("No job description found.");
        if (jd.ParsedAtUtc is null) jd = await ParseAsync(jd.Id, ct).ConfigureAwait(false);
        var profile = await _profile.GetAsync(ct).ConfigureAwait(false);
        var gaps = ComputeGaps(jd.Parsed, profile);
        var days = Math.Clamp(daysUntilInterview <= 0 ? 3 : daysUntilInterview, 1, 14);
        var plan = new List<string>();
        var required = jd.Parsed.RequiredSkills.Take(8).ToList();
        var gapSkills = gaps.Where(g => !g.HasEvidence).Select(g => g.Skill).Take(5).ToList();
        for (var day = 1; day <= days; day++)
        {
            var focus = new List<string>();
            if (day == 1)
            {
                focus.Add($"Review the JD and your resume alignment for {jd.Title}{(string.IsNullOrWhiteSpace(jd.Company) ? string.Empty : " at " + jd.Company)} (match {jd.MatchScore:P0}).");
                focus.Add("Prepare your 90-second \"tell me about yourself\" tailored to the role's top skills: " + string.Join(", ", required.Take(4)));
                if (gapSkills.Count > 0) focus.Add($"Start closing the top gap: {gapSkills[0]} — build one small proof point you can describe.");
            }
            else if (day == days)
            {
                focus.Add("Mock interview: 3 behavioral questions (STAR) and 2 role-specific technical questions.");
                focus.Add("Prepare 4 questions for the interviewer: team goals, success in 90 days, tech/business constraints, next steps.");
                focus.Add("Confirm logistics: time, platform, interviewer names, and your saved salary range.");
            }
            else
            {
                var skill = required.Count > 0 ? required[(day - 1) % required.Count] : jd.Parsed.Keywords.FirstOrDefault() ?? "the role's core skills";
                focus.Add($"Deep-dive practice on {skill}: prepare a concrete example + one trade-off story.");
                if (gapSkills.Count > 0) focus.Add($"Close the gap on {gapSkills[(day - 1) % gapSkills.Count]}: review fundamentals and draft a short talking point.");
                if (jd.Parsed.InterviewProcessHints.Count > 0) focus.Add("Rehearse for the stated process: " + string.Join("; ", jd.Parsed.InterviewProcessHints.Take(3)));
                if (profile.Stories.Count == 0) focus.Add("Add 2–3 STAR stories to your Profile so every behavioral answer is grounded in real examples.");
            }
            plan.Add($"Day {day}: " + string.Join(" ", focus));
        }
        if (profile.Stories.Count > 0 && days > 1) plan.Add($"Rehearse your strongest existing stories tagged [{string.Join(", ", profile.Stories.SelectMany(s => s.Tags).Distinct().Take(5))}] out loud once each.");
        if (gaps.Any(g => !g.HasEvidence)) plan.Add("Do not claim skills without evidence — for gaps, say what you have done that is adjacent and how quickly you ramp up.");
        jd.PrepPlan = plan;
        await SaveAsync(jd, ct).ConfigureAwait(false);
        return plan;
    }

    public async Task<JobDescription> SetTargetAsync(string? jdId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var jd = Get(jdId) ?? throw new InvalidOperationException("No job description found to set as target.");
        foreach (var other in _jds) other.IsTarget = other.Id == jd.Id;
        jd.IsTarget = true;
        await SaveAsync(jd, ct).ConfigureAwait(false);
        foreach (var other in _jds.Where(j => j.Id != jd.Id && !j.IsTarget).ToList()) await _store.SaveAsync(Kind, other.Id, other, ct).ConfigureAwait(false);
        // Ensure a "target" tag exists in the KB so the RAG layer can boost it.
        try
        {
            await _kb.DeleteByTagAsync("target-jd", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(jd.RawText))
                await _kb.IngestTextAsync($"Target JD — {jd.Title}{(string.IsNullOrWhiteSpace(jd.Company) ? string.Empty : " @ " + jd.Company)}", jd.RawText, "interview", new List<string> { "target-jd", "jd" }, "jd", "jd://" + jd.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) { _logger.Log("WARN", "Target JD could not be indexed in the knowledge base", ex); }
        _logger.Log("INFO", $"Target JD set: {jd.Title}.");
        return jd;
    }

    public async Task<string> ResearchCompanyAsync(string? jdId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var jd = Get(jdId) ?? throw new InvalidOperationException("No job description found.");
        var refs = await _kb.QueryAsync($"{jd.Company} company research {jd.Title} {string.Join(" ", jd.Parsed.Keywords.Take(4))}", 4, null, ct).ConfigureAwait(false);
        string research = string.Empty;
        var llmUsed = false;
        if (_llm.IsConfigured)
        {
            try
            {
                var reply = await _llm.CompleteAsync(
                    "You are a job-interview research assistant. Produce a concise company brief: what the company does, likely business model, recent trends you are genuinely confident about, and smart questions for the candidate to ask. Clearly separate 'known/confident' from 'verify before the interview'. Never invent funding, revenue, headcount, clients or news.",
                    $"COMPANY: {jd.Company}\nROLE: {jd.Title}\nJD EXCERPT:\n{TextUtils.TruncateChars(jd.RawText, 3000)}" + (refs.Count > 0 ? "\nLOCAL REFERENCES:\n" + string.Join("\n", refs.Select(r => $"[{r.Title}] {TextUtils.TruncateChars(r.Text, 500)}")) : string.Empty), ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(reply)) { research = reply.Trim(); llmUsed = true; }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logger.Log("WARN", "LLM company research failed", ex); }
        }
        if (!llmUsed)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Company research (offline — verify before the interview): {jd.Company}");
            sb.AppendLine("- Role: " + jd.Title + (jd.Parsed.Seniority.Length > 0 ? $" ({jd.Parsed.Seniority})" : string.Empty));
            if (jd.Url.Length > 0) sb.AppendLine("- Posting URL: " + jd.Url + " — read the About/Careers pages for mission, product and recent announcements.");
            sb.AppendLine("- Questions to ask: What are the team's top goals for the next 6–12 months? How is success measured in this role? What does the interview process look like? What are the biggest technical/business constraints right now?");
            if (refs.Count > 0) { sb.AppendLine("- From your knowledge base:"); foreach (var r in refs.Take(3)) sb.AppendLine($"  • [{r.Title}] {TextUtils.FirstSentences(r.Text, 2)}"); }
            sb.AppendLine("- Configure an LLM in Settings to generate a richer brief.");
            research = sb.ToString().Trim();
        }
        jd.CompanyResearch = research;
        await SaveAsync(jd, ct).ConfigureAwait(false);
        return research;
    }

    public async Task<bool> DeleteAsync(string jdId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var jd = Get(jdId);
        if (jd is null) return false;
        _jds.Remove(jd);
        await _store.DeleteAsync(Kind, jd.Id, ct).ConfigureAwait(false);
        Changed?.Invoke();
        return true;
    }

    private static string GuessTitle(string text)
    {
        var lines = (text ?? string.Empty).Split('\n').Select(l => Regex.Replace(l, @"\s+", " ").Trim()).Where(l => l.Length > 0).ToList();
        var candidate = lines.FirstOrDefault(l => l.Length is >= 3 and <= 80 && !l.Contains(',')) ?? lines.FirstOrDefault() ?? "Untitled role";
        return TextUtils.TruncateChars(candidate, 80);
    }

    private static string GuessCompany(string text)
    {
        var m = Regex.Match(text ?? string.Empty, @"\b(?:at|join|with)\s+([A-Z][A-Za-z0-9&.\-]+(?:\s+[A-Z][A-Za-z0-9&.\-]+){0,2})(?:\s*,|\s+is|\s+we|\s+as|\s*$)", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
    }

    private static List<string> ReadList(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonArray arr)
            return arr.Select(x => TextUtils.NormalizeWhitespace(x?.ToString())).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new List<string>();
    }

    private static IEnumerable<string> Merge(IEnumerable<string> first, IEnumerable<string> second) =>
        first.Concat(second).Select(s => TextUtils.NormalizeWhitespace(s)).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

    public static ParsedJd ParseRules(string rawText)
    {
        var text = rawText ?? string.Empty;
        var parsed = new ParsedJd();
        foreach (var skill in KnownSkills)
        {
            if (!Regex.IsMatch(text, $@"(?<![A-Za-z0-9+#.]){Regex.Escape(skill)}(?![A-Za-z0-9+#])", RegexOptions.IgnoreCase)) continue;
            parsed.RequiredSkills.Add(skill);
            if (!parsed.Keywords.Contains(skill, StringComparer.OrdinalIgnoreCase)) parsed.Keywords.Add(skill);
        }
        var lines = text.Split('\n').Select(l => Regex.Replace(l, @"\s+", " ").Trim()).Where(l => l.Length > 2).ToList();
        string section = string.Empty;
        foreach (var line in lines)
        {
            if (Regex.IsMatch(line, @"^[\W_]*nice[- ]to[- ]have|^[\W_]*preferred\b|^[\W_]*bonus\b|^[\W_]*plus(es)?\b", RegexOptions.IgnoreCase)) { section = "nice"; continue; }
            if (Regex.IsMatch(line, @"^[\W_]*(requirements?|what you'?ll need|what we'?re looking for|must[- ]have|qualifications?|who you are)\b", RegexOptions.IgnoreCase)) { section = "requirements"; continue; }
            if (Regex.IsMatch(line, @"^[\W_]*(responsibilities|what you'?ll do|the role|your role|duties|day[- ]to[- ]day)\b", RegexOptions.IgnoreCase)) { section = "responsibilities"; continue; }
            if (Regex.IsMatch(line, @"^[\W_]*(interview process|hiring process|our process|how we hire)\b", RegexOptions.IgnoreCase)) { section = "process"; continue; }
            if (Regex.IsMatch(line, @"^[\W_]*(benefits|perks|about (us|the company)|equal opportunity|compensation|salary)\b", RegexOptions.IgnoreCase)) { section = "other"; continue; }
            if (line.Length > 70 && !Regex.IsMatch(line, @"^[•●▪◦*\-–—]|^\d+[.)]")) continue;
            var bullet = Regex.Replace(line, @"^(?:[•●▪◦*\-–—]|\d+[.)])\s*", string.Empty).Trim();
            if (bullet.Length < 8) continue;
            if (section == "requirements")
            {
                if (parsed.Qualifications.Count < 12 && !parsed.Qualifications.Contains(bullet)) parsed.Qualifications.Add(bullet);
            }
            else if (section == "responsibilities")
            {
                if (parsed.Responsibilities.Count < 12 && !parsed.Responsibilities.Contains(bullet)) parsed.Responsibilities.Add(bullet);
            }
            else if (section == "process")
            {
                if (parsed.InterviewProcessHints.Count < 8 && !parsed.InterviewProcessHints.Contains(bullet)) parsed.InterviewProcessHints.Add(bullet);
            }
            else if (section == "nice" && parsed.NiceToHaveSkills.Count < 20)
            {
                foreach (var skill in KnownSkills)
                    if (Regex.IsMatch(bullet, $@"(?<![A-Za-z0-9+#.]){Regex.Escape(skill)}(?![A-Za-z0-9+#])", RegexOptions.IgnoreCase) && !parsed.NiceToHaveSkills.Contains(skill, StringComparer.OrdinalIgnoreCase) && !parsed.RequiredSkills.Contains(skill, StringComparer.OrdinalIgnoreCase))
                        parsed.NiceToHaveSkills.Add(skill);
            }
        }
        if (parsed.RequiredSkills.Count == 0)
        {
            // No known skill matched: fall back to capitalized / frequent tokens so the match score is still meaningful.
            foreach (var token in TextUtils.Tokenize(text).Where(t => t.Length > 3).GroupBy(t => t).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(12))
                if (!parsed.Keywords.Contains(token, StringComparer.OrdinalIgnoreCase)) parsed.Keywords.Add(token);
        }
        var lower = text.ToLowerInvariant();
        parsed.Seniority = Regex.IsMatch(lower, @"\b(principal|staff|lead|head of|director)\b") ? "staff" : Regex.IsMatch(lower, @"\bsenior\b|\bsr\.?\b|\b5\+? years\b|\b7\+? years\b") ? "senior" :
            Regex.IsMatch(lower, @"\bjunior\b|\bentry[- ]level\b|\bgraduate\b|\bintern\b") ? "junior" : Regex.IsMatch(lower, @"\bmid[- ]level\b|\b3\+? years\b") ? "mid" : "mid";
        var team = Regex.Match(text, @"\bteam of (\d{1,3})\b|\b(\d{1,3})[- ]person team\b", RegexOptions.IgnoreCase);
        if (team.Success) parsed.TeamSize = team.Groups[1].Success ? team.Groups[1].Value : team.Groups[2].Value;
        if (parsed.InterviewProcessHints.Count == 0)
        {
            foreach (var hint in new[] { "recruiter screen", "technical screen", "coding", "system design", "behavioral", "hiring manager", "panel", "take-home", "onsite" })
                if (Regex.IsMatch(lower, Regex.Escape(hint))) parsed.InterviewProcessHints.Add(hint);
        }
        if (!string.IsNullOrWhiteSpace(text))
            parsed.Keywords.AddRange(new[] { "communication", "ownership", "collaboration", "problem solving" }.Where(k => Regex.IsMatch(lower, Regex.Escape(k))).Where(k => !parsed.Keywords.Contains(k, StringComparer.OrdinalIgnoreCase)));
        return parsed;
    }

    public static double ComputeMatch(ParsedJd parsed, UserProfile profile)
    {
        if (parsed.RequiredSkills.Count == 0 && parsed.Keywords.Count == 0) return 0;
        var evidence = BuildEvidence(profile);
        var required = parsed.RequiredSkills.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        double skillScore;
        if (required.Count > 0)
            skillScore = required.Count(s => evidence.Contains(s.ToLowerInvariant())) / (double)required.Count;
        else
            skillScore = parsed.Keywords.Count(k => evidence.Contains(k.ToLowerInvariant())) / (double)Math.Max(1, parsed.Keywords.Count);
        var keywordScore = parsed.Keywords.Count == 0 ? skillScore : parsed.Keywords.Distinct(StringComparer.OrdinalIgnoreCase).Count(k => evidence.Contains(k.ToLowerInvariant())) / (double)parsed.Keywords.Count;
        var nice = parsed.NiceToHaveSkills.Count == 0 ? skillScore : parsed.NiceToHaveSkills.Count(s => evidence.Contains(s.ToLowerInvariant())) / (double)parsed.NiceToHaveSkills.Count;
        var score = required.Count > 0 ? skillScore * 0.6 + keywordScore * 0.25 + nice * 0.15 : keywordScore * 0.8 + nice * 0.2;
        return Math.Round(Math.Clamp(score, 0, 1), 3);
    }

    public static List<SkillGap> ComputeGaps(ParsedJd parsed, UserProfile profile)
    {
        var evidenceText = BuildEvidence(profile);
        var gaps = new List<SkillGap>();
        foreach (var skill in parsed.RequiredSkills.Concat(parsed.NiceToHaveSkills).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var isRequired = parsed.RequiredSkills.Contains(skill, StringComparer.OrdinalIgnoreCase);
            var has = evidenceText.Contains(skill.ToLowerInvariant());
            var profileSkill = profile.Skills.FirstOrDefault(s => s.Name.Equals(skill, StringComparison.OrdinalIgnoreCase));
            var achievement = profile.Achievements.FirstOrDefault(a => a.Text.Contains(skill, StringComparison.OrdinalIgnoreCase));
            gaps.Add(new SkillGap
            {
                Skill = skill,
                IsRequired = isRequired,
                HasEvidence = has,
                Evidence = profileSkill is not null ? $"{profileSkill.Level}{(profileSkill.Years > 0 ? $", {profileSkill.Years:0.#} yrs" : string.Empty)}" : achievement is not null ? TextUtils.TruncateChars(achievement.Text, 120) : string.Empty,
                Recommendation = has
                    ? (isRequired ? "Prepare a concrete example using this skill." : "Nice to have — mention briefly if relevant.")
                    : (isRequired ? $"No evidence in your profile. Prepare an honest adjacent-skills answer and learn the fundamentals (or add real evidence to your Profile if you have it)." : "Optional — mention adjacent experience only if asked.")
            });
        }
        return gaps.OrderByDescending(g => g.IsRequired).ThenBy(g => g.HasEvidence).ToList();
    }

    private static string BuildEvidence(UserProfile profile)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(' ').Append(profile.ResumeRaw ?? string.Empty).Append(' ');
        sb.Append(string.Join(" ", profile.Skills.Select(s => s.Name + " " + s.Context))).Append(' ');
        sb.Append(string.Join(" ", profile.ResumeBullets)).Append(' ');
        sb.Append(string.Join(" ", profile.Achievements.Select(a => a.Text + " " + a.Tags.Count))).Append(' ');
        sb.Append(string.Join(" ", profile.Stories.Select(s => s.Text + " " + string.Join(" ", s.Tags))));
        return sb.ToString().ToLowerInvariant();
    }
}
