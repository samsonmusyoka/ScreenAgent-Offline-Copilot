using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public sealed class ProfileLookupResult
{
    public bool HasResume { get; set; }
    public List<StarStory> Stories { get; set; } = new();
    public List<Achievement> Achievements { get; set; } = new();
    public List<Skill> Skills { get; set; } = new();
    public double BestStoryScore { get; set; }
    public string Warning { get; set; } = string.Empty;
    public string ContextText { get; set; } = string.Empty;
    public SalaryInfo Salary { get; set; } = new();
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
}

/// <summary>Career file: resume, skills, achievements, STAR stories, salary and preferences. Encrypted at rest via DocumentStore.</summary>
public sealed class ProfileService
{
    private const string Kind = "profile";
    private const string Id = "me";
    private const string ProfileTag = "profile-embedding";
    private readonly DocumentStore _store;
    private readonly KnowledgeBaseService _kb;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UserProfile _profile = new();
    private bool _loaded;

    public event Action<UserProfile>? Changed;
    public UserProfile Current => _profile;

    public ProfileService(DocumentStore store, KnowledgeBaseService kb, IAppLogger logger)
    {
        _store = store;
        _kb = kb;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded) return;
            _profile = await _store.LoadAsync<UserProfile>(Kind, Id, ct).ConfigureAwait(false) ?? new UserProfile();
            _loaded = true;
        }
        finally { _gate.Release(); }
    }

    private async Task SaveAsync(CancellationToken ct = default)
    {
        _profile.UpdatedAtUtc = DateTime.UtcNow;
        await _store.SaveAsync(Kind, Id, _profile, ct).ConfigureAwait(false);
        Changed?.Invoke(_profile);
    }

    public async Task<UserProfile> GetAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        return _profile;
    }

    public async Task<UserProfile> ImportResumeAsync(string? path, string? text, bool replace = true, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        string raw;
        if (!string.IsNullOrWhiteSpace(path))
        {
            raw = await DocumentTextExtractor.ExtractAsync(path, ct).ConfigureAwait(false);
            _profile.Documents.Add(new ProfileDocument { Name = Path.GetFileName(path), Kind = "resume", Path = path });
        }
        else raw = text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) throw new ArgumentException("Resume path or text is required.");
        if (replace)
        {
            _profile.ResumeRaw = raw;
            _profile.ResumeBullets.Clear();
            _profile.Skills.Clear();
            _profile.Achievements.Clear();
        }
        else
        {
            _profile.ResumeRaw = string.IsNullOrWhiteSpace(_profile.ResumeRaw) ? raw : _profile.ResumeRaw + "\n\n" + raw;
        }
        ParseResumeIntoProfile();
        await SaveAsync(ct).ConfigureAwait(false);
        await ReindexAsync(ct).ConfigureAwait(false);
        _logger.Log("INFO", $"Resume imported and parsed for {_profile.Name} ({_profile.Skills.Count} skills, {_profile.Stories.Count} stories).");
        return _profile;
    }

    public async Task<UserProfile> ParseResumeAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        ParseResumeIntoProfile();
        await SaveAsync(ct).ConfigureAwait(false);
        await ReindexAsync(ct).ConfigureAwait(false);
        return _profile;
    }

    private void ParseResumeIntoProfile()
    {
        var raw = _profile.ResumeRaw ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return;
        var lines = raw.Split('\n').Select(l => Regex.Replace(l, @"\s+", " ").Trim()).Where(l => l.Length > 0).ToList();

        var email = Regex.Match(raw, @"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase);
        if (email.Success) _profile.Email = email.Value;
        var phone = Regex.Match(raw, @"(?:\+?\d{1,3}[\s.\-()]*)?(?:\(?\d{3}\)?[\s.\-]*)\d{3}[\s.\-]*\d{4}");
        if (phone.Success) _profile.Phone = phone.Value.Trim();
        var linked = Regex.Match(raw, @"(?:https?://)?(?:www\.)?linkedin\.com/in/[\w\-%]+", RegexOptions.IgnoreCase);
        if (linked.Success) _profile.LinkedIn = linked.Value;

        if (string.IsNullOrWhiteSpace(_profile.Name) && lines.Count > 0)
        {
            var candidate = lines[0];
            if (candidate.Length is >= 2 and <= 60 && !candidate.Contains('@') && !candidate.Any(char.IsDigit) &&
                !Regex.IsMatch(candidate, @"\b(resume|curriculum vitae|cv|profile)\b", RegexOptions.IgnoreCase) &&
                Regex.IsMatch(candidate, @"^[\p{L}][\p{L}\s.'\-]+$"))
                _profile.Name = candidate;
        }
        if (string.IsNullOrWhiteSpace(_profile.Headline) && lines.Count > 1)
        {
            var second = lines[1];
            if (second.Length <= 100 && !second.Contains('@') && !second.Any(char.IsDigit)) _profile.Headline = second;
        }
        var location = lines.FirstOrDefault(l => Regex.IsMatch(l, @"^[A-Za-z .\-]+,\s*[A-Z]{2}(,\s*[A-Za-z ]+)?$") || Regex.IsMatch(l, @"\b(remote|hybrid)\b.*\b[A-Z][a-z]+,\s*[A-Z]{2}\b"));
        if (!string.IsNullOrWhiteSpace(location)) _profile.Location = location;

        // Bullets
        _profile.ResumeBullets.Clear();
        foreach (var line in lines)
        {
            var m = Regex.Match(line, @"^(?:[•●▪◦*\-–—]|\d+[.)])\s*(.+)$");
            if (m.Success && m.Groups[1].Value.Length >= 18) _profile.ResumeBullets.Add(m.Groups[1].Value.Trim());
            if (_profile.ResumeBullets.Count >= 40) break;
        }
        if (_profile.ResumeBullets.Count == 0)
        {
            foreach (var sentence in TextUtils.Sentences(raw).Where(s => s.Length >= 40).Take(12)) _profile.ResumeBullets.Add(sentence);
        }

        // Skills
        var known = new[]
        {
            "C#", ".NET", "ASP.NET", "Python", "Java", "JavaScript", "TypeScript", "React", "Angular", "Vue", "Node.js", "Go", "Golang", "Rust",
            "SQL", "PostgreSQL", "MySQL", "SQL Server", "MongoDB", "Redis", "Docker", "Kubernetes", "AWS", "Azure", "GCP", "Terraform", "Kafka",
            "RabbitMQ", "GraphQL", "REST", "gRPC", "Microservices", "Distributed Systems", "System Design", "CI/CD", "Git", "Linux",
            "Machine Learning", "Data Analysis", "Excel", "Tableau", "Power BI", "Salesforce", "Agile", "Scrum", "Leadership", "Communication",
            "Project Management", "Product Management", "Customer Success", "Negotiation", "C++", "Express", "Django", "Flask", "Spring Boot"
        };
        foreach (var skill in known)
        {
            if (!Regex.IsMatch(raw, $@"(?<![A-Za-z0-9+#.]){Regex.Escape(skill)}(?![A-Za-z0-9+#])", RegexOptions.IgnoreCase)) continue;
            var yearsMatch = Regex.Match(raw, Regex.Escape(skill) + @"[^\n]{0,30}?(\d+(?:\.\d+)?)\+?\s*(?:years?|yrs?)", RegexOptions.IgnoreCase);
            var years = yearsMatch.Success ? double.Parse(yearsMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            AddOrUpdateSkill(skill, years);
        }
        // Explicit "Skills: A, B, C" section
        var skillSection = Regex.Match(raw, @"(?ims)^\s*(?:technical\s+)?skills\s*[:\-]?\s*(.+?)(?=^\s*[A-Z][A-Za-z ]{2,30}\s*:?\s*$|\z)");
        if (skillSection.Success)
        {
            foreach (var token in Regex.Split(skillSection.Groups[1].Value, @"[,;|•●\n]"))
            {
                var name = Regex.Replace(token, @"^[\s\-–—]+|[\s.]+$", string.Empty).Trim();
                if (name.Length is >= 2 and <= 40 && !name.Contains(':') && !Regex.IsMatch(name, @"\b(and|with|years?|experience)\b", RegexOptions.IgnoreCase) && _profile.Skills.All(s => !s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    _profile.Skills.Add(new Skill { Name = name, Level = "intermediate", Years = 0, Context = "resume" });
            }
        }

        // Achievements from quantified bullets
        foreach (var bullet in _profile.ResumeBullets)
        {
            var metric = Regex.Match(bullet, @"\b(?:\$?\d+(?:\.\d+)?\s*(?:%|percent|x|k|m|bn|million|billion)|\$\s?\d[\d,.]*(?:k|m|bn)?)\b", RegexOptions.IgnoreCase);
            if (!metric.Success) continue;
            if (_profile.Achievements.Any(a => a.Text == bullet)) continue;
            _profile.Achievements.Add(new Achievement
            {
                Topic = InferTopic(bullet),
                Text = bullet,
                Metric = metric.Value,
                Tags = InferTags(bullet)
            });
        }
        if (string.IsNullOrWhiteSpace(_profile.Signature))
            _profile.Signature = string.IsNullOrWhiteSpace(_profile.Name) ? "Best regards" : $"Best regards,\n{_profile.Name}";
    }

    private void AddOrUpdateSkill(string name, double years)
    {
        var existing = _profile.Skills.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            _profile.Skills.Add(new Skill
            {
                Name = name,
                Years = years,
                Level = years >= 5 ? "expert" : years >= 2 ? "intermediate" : years > 0 ? "beginner" : "intermediate",
                Context = "resume"
            });
        }
        else if (years > existing.Years)
        {
            existing.Years = years;
            existing.Level = years >= 5 ? "expert" : years >= 2 ? "intermediate" : "beginner";
        }
    }

    private static string InferTopic(string text)
    {
        var lower = text.ToLowerInvariant();
        foreach (var pair in new (string Topic, string[] Words)[]
        {
            ("leadership", new[] { "led", "lead", "managed", "manager", "mentored", "team" }),
            ("revenue", new[] { "revenue", "sales", "arr", "mrr", "closed", "grew" }),
            ("cost", new[] { "cost", "saved", "reduced spend", "efficiency" }),
            ("customer", new[] { "customer", "churn", "retention", "nps", "satisfaction" }),
            ("performance", new[] { "latency", "performance", "faster", "throughput", "uptime" }),
            ("delivery", new[] { "launched", "delivered", "shipped", "release" }),
            ("risk", new[] { "incident", "outage", "risk", "compliance", "security" })
        })
            if (pair.Words.Any(w => lower.Contains(w))) return pair.Topic;
        return "general";
    }

    private static List<string> InferTags(string text)
    {
        var known = new[] { "leadership", "team", "conflict", "failure", "deadline", "customer", "growth", "crisis", "launch", "revenue", "cost", "performance", "scaling", "migration", "incident", "mentoring", "ownership", "innovation", "data" };
        var lower = text.ToLowerInvariant();
        var tags = known.Where(lower.Contains).ToList();
        if (tags.Count == 0) tags.Add("general");
        return tags;
    }

    public async Task AddSkillAsync(string name, string level, double years, string context, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(name)) return;
        AddOrUpdateSkill(name.Trim(), years);
        var skill = _profile.Skills.First(s => s.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(level)) skill.Level = level;
        if (!string.IsNullOrWhiteSpace(context)) skill.Context = context;
        await SaveAsync(ct).ConfigureAwait(false);
        await ReindexAsync(ct).ConfigureAwait(false);
    }

    public async Task AddStoryAsync(List<string> tags, string text, string metrics, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return;
        var story = new StarStory { Title = TextUtils.TruncateChars(text, 60), Tags = tags ?? new List<string>(), Text = text.Trim(), Metrics = metrics ?? string.Empty };
        _profile.Stories.Add(story);
        await SaveAsync(ct).ConfigureAwait(false);
        await ReindexAsync(ct).ConfigureAwait(false);
    }

    public async Task AddAchievementAsync(string topic, string text, string metric, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return;
        _profile.Achievements.Add(new Achievement { Topic = topic ?? "general", Text = text.Trim(), Metric = metric ?? string.Empty, Tags = InferTags(text) });
        await SaveAsync(ct).ConfigureAwait(false);
        await ReindexAsync(ct).ConfigureAwait(false);
    }

    public async Task SetSalaryAsync(double? current, double? targetMin, double? targetMax, string currency, bool flexible, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        _profile.Salary.Current = current;
        _profile.Salary.TargetMin = targetMin;
        _profile.Salary.TargetMax = targetMax;
        if (!string.IsNullOrWhiteSpace(currency)) _profile.Salary.Currency = currency.ToUpperInvariant();
        _profile.Salary.Flexible = flexible;
        await SaveAsync(ct).ConfigureAwait(false);
    }

    public async Task SetPreferencesAsync(List<string> roles, string remote, List<string> locations, string seniority, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        _profile.Preferences.Roles = roles ?? new List<string>();
        if (!string.IsNullOrWhiteSpace(remote)) _profile.Preferences.Remote = remote;
        _profile.Preferences.Locations = locations ?? new List<string>();
        if (!string.IsNullOrWhiteSpace(seniority)) _profile.Preferences.Seniority = seniority;
        await SaveAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> ReindexAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (!_profile.HasResume) return 0;
        await _kb.DeleteByTagAsync(ProfileTag, ct).ConfigureAwait(false);
        var header = $"{_profile.Name}\n{_profile.Headline}\n{_profile.Location}\n{_profile.Email}\n{_profile.LinkedIn}\n";
        var resumeText = header + "\n" + _profile.ResumeRaw;
        var docs = 0;
        await _kb.IngestTextAsync("Profile — Resume", resumeText, "profile", new List<string> { ProfileTag }, "profile", "profile://resume", ct).ConfigureAwait(false);
        docs++;
        if (_profile.Stories.Count > 0)
        {
            var storyText = string.Join("\n\n", _profile.Stories.Select(s => $"STORY: {s.Title}\nTAGS: {string.Join(", ", s.Tags)}\n{s.Text}\nMETRICS: {s.Metrics}")) + "\n\nACHIEVEMENTS:\n" + string.Join("\n", _profile.Achievements.Select(a => $"- [{a.Topic}] {a.Text} (metric: {a.Metric})"));
            await _kb.IngestTextAsync("Profile — STAR stories & achievements", storyText, "profile", new List<string> { ProfileTag }, "profile", "profile://stories", ct).ConfigureAwait(false);
            docs++;
        }
        else if (_profile.Achievements.Count > 0)
        {
            var achText = string.Join("\n", _profile.Achievements.Select(a => $"- [{a.Topic}] {a.Text} (metric: {a.Metric})"));
            await _kb.IngestTextAsync("Profile — Achievements", achText, "profile", new List<string> { ProfileTag }, "profile", "profile://achievements", ct).ConfigureAwait(false);
            docs++;
        }
        var skillText = "SKILLS:\n" + string.Join("\n", _profile.Skills.Select(s => $"- {s.Name} ({s.Level}, {s.Years:0.#} years) {s.Context}")) +
                        "\n\nPREFERENCES:\n" + $"{_profile.Preferences.Seniority} {string.Join(", ", _profile.Preferences.Roles)}; remote={_profile.Preferences.Remote}; locations={string.Join(", ", _profile.Preferences.Locations)}";
        await _kb.IngestTextAsync("Profile — Skills & preferences", skillText, "profile", new List<string> { ProfileTag }, "profile", "profile://skills", ct).ConfigureAwait(false);
        docs++;
        return docs;
    }

    public async Task<ProfileLookupResult> LookupAsync(IEnumerable<string> topicTags, string? questionType, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var result = new ProfileLookupResult
        {
            HasResume = _profile.HasResume,
            Name = _profile.Name,
            Email = _profile.Email,
            Signature = _profile.Signature,
            Salary = _profile.Salary
        };
        if (!_profile.HasResume)
        {
            result.Warning = "No resume imported yet. Add your resume in the Profile tab so answers can be grounded in real experience.";
            return result;
        }
        var keywords = topicTags.SelectMany(t => TextUtils.Tokenize(t)).Where(w => w.Length > 2).ToList();
        if (questionType is QuestionTypes.BehavioralStar or QuestionTypes.BehavioralNonStar or QuestionTypes.Competency or QuestionTypes.CultureFit or QuestionTypes.Situational)
        {
            keywords.AddRange(new[] { "team", "led", "leadership", "project", "deadline", "impact", "customer", "problem", "result" });
        }
        var topics = keywords.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        double Score(string text, IEnumerable<string>? tags = null)
        {
            var tokens = new HashSet<string>(TextUtils.Tokenize(text), StringComparer.OrdinalIgnoreCase);
            if (tags is not null) foreach (var t in tags) tokens.Add(t.ToLowerInvariant());
            if (topics.Count == 0) return tags is not null && tags.Any() ? 0.5 : 0.2;
            return topics.Count(tokens.Contains) / (double)topics.Count;
        }

        var scoredStories = _profile.Stories
            .Select(s => (Story: s, Score: Score(s.Text + " " + s.Title + " " + s.Metrics, s.Tags) + (s.Metrics.Length > 0 ? 0.1 : 0)))
            .OrderByDescending(x => x.Score)
            .Take(2)
            .ToList();
        result.BestStoryScore = scoredStories.Count > 0 ? scoredStories[0].Score : 0;
        result.Stories = scoredStories.Select(x => x.Story).ToList();
        result.Achievements = _profile.Achievements.OrderByDescending(a => Score(a.Text + " " + a.Metric + " " + a.Topic, a.Tags)).Take(4).ToList();
        result.Skills = _profile.Skills.OrderByDescending(s => Score(s.Name + " " + s.Context, new[] { s.Name })).Take(8).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Candidate: {_profile.Name}" + (string.IsNullOrWhiteSpace(_profile.Headline) ? string.Empty : $" — {_profile.Headline}"));
        if (result.Stories.Count > 0)
        {
            sb.AppendLine("Relevant STAR stories:");
            foreach (var s in result.Stories.Where(st => !string.IsNullOrWhiteSpace(st.Text)))
                sb.AppendLine($"- {s.Title} [{string.Join(", ", s.Tags)}]: {s.Text}" + (string.IsNullOrWhiteSpace(s.Metrics) ? string.Empty : $" (metrics: {s.Metrics})"));
        }
        if (result.Achievements.Count > 0)
        {
            sb.AppendLine("Relevant achievements:");
            foreach (var a in result.Achievements) sb.AppendLine($"- [{a.Topic}] {a.Text}" + (string.IsNullOrWhiteSpace(a.Metric) ? string.Empty : $" (metric: {a.Metric})"));
        }
        if (result.Skills.Count > 0)
            sb.AppendLine("Skills: " + string.Join("; ", result.Skills.Select(s => $"{s.Name} ({s.Level}{(s.Years > 0 ? $", {s.Years:0.#}y" : string.Empty)})")));
        if (_profile.ResumeBullets.Count > 0)
        {
            sb.AppendLine("Resume highlights:");
            foreach (var b in _profile.ResumeBullets.Take(5)) sb.AppendLine("- " + b);
        }
        result.ContextText = sb.ToString().Trim();
        if (_profile.Stories.Count == 0)
            result.Warning = "No STAR story saved yet. Add one in the Profile tab for a stronger behavioral answer.";
        else if (result.BestStoryScore < 0.15 && topics.Count > 0)
            result.Warning = $"No saved story directly matches [{string.Join(", ", topicTags)}]. Add a story in the Profile tab; answers will use general resume evidence and must not invent details.";
        return result;
    }

    public async Task<string> ExportAsync(string format, string? path, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var fmt = (format ?? "json").ToLowerInvariant();
        var dir = new AppPaths().ExportDirectory;
        var target = string.IsNullOrWhiteSpace(path) ? Path.Combine(dir, $"profile-{DateTime.Now:yyyyMMdd-HHmmss}.{fmt}") : (Path.IsPathRooted(path) ? path : Path.Combine(dir, path));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        switch (fmt)
        {
            case "json":
                await File.WriteAllTextAsync(target, JsonSerializer.Serialize(_profile, JsonDefaults.Indented), ct).ConfigureAwait(false);
                break;
            case "docx":
                DocumentTextExtractor.WriteDocx(target, string.IsNullOrWhiteSpace(_profile.Name) ? "Profile" : _profile.Name, ProfileLines());
                break;
            case "pdf":
                SimplePdfWriter.Write(target, string.IsNullOrWhiteSpace(_profile.Name) ? "Profile" : _profile.Name, ProfileLines());
                break;
            default:
                await File.WriteAllTextAsync(target, string.Join("\n", ProfileLines()), ct).ConfigureAwait(false);
                break;
        }
        return target;
    }

    private List<string> ProfileLines()
    {
        var lines = new List<string> { _profile.Headline, _profile.Email, _profile.Phone, _profile.Location, _profile.LinkedIn, string.Empty };
        lines.Add("SKILLS"); lines.AddRange(_profile.Skills.Select(s => $"- {s.Name}: {s.Level} ({s.Years:0.#} yrs) {s.Context}"));
        lines.Add(string.Empty); lines.Add("ACHIEVEMENTS"); lines.AddRange(_profile.Achievements.Select(a => $"- [{a.Topic}] {a.Text} ({a.Metric})"));
        lines.Add(string.Empty); lines.Add("STAR STORIES");
        foreach (var s in _profile.Stories) { lines.Add($"- {s.Title} [{string.Join(", ", s.Tags)}]"); lines.Add(s.Text); lines.Add("Metrics: " + s.Metrics); }
        lines.Add(string.Empty); lines.Add("SALARY"); lines.Add(_profile.Salary.HasRange ? $"{_profile.Salary.RangeText} (flexible: {_profile.Salary.Flexible})" : "Not set");
        lines.Add(string.Empty); lines.Add("PREFERENCES"); lines.Add($"{_profile.Preferences.Seniority}; {string.Join(", ", _profile.Preferences.Roles)}; {_profile.Preferences.Remote}; {string.Join(", ", _profile.Preferences.Locations)}");
        return lines;
    }
}
