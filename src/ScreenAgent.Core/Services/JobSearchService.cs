using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Pluggable job search over free/no-key boards by default (Remotive, RemoteOK, Arbeitnow) plus
/// optional keyed providers (USAJobs, Adzuna, JSearch). Respects provider terms by sending low request
/// volumes, surfacing provider errors, and de-duplicating results. Saved listings are encrypted at rest.
/// </summary>
public sealed class JobSearchService
{
    private const string Kind = "job_listing";
    private readonly SettingsService _settings;
    private readonly ProfileService _profile;
    private readonly JobDescriptionService _jds;
    private readonly DocumentStore _store;
    private readonly IAppLogger _logger;
    private readonly Dictionary<string, IJobProvider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<JobListing> _saved = new();
    private readonly List<JobListing> _lastResults = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public event Action? ResultsChanged;

    public SchedulerService? Scheduler { get; set; }
    public IReadOnlyList<JobListing> LastResults => _lastResults.ToList();
    public IReadOnlyList<JobListing> Saved => _saved.OrderByDescending(j => j.MatchScore).ToList();
    public IReadOnlyList<string> ProviderNames => _providers.Keys.OrderBy(k => k).ToList();
    public IReadOnlyList<string> NoKeyProviders => _providers.Values.Where(p => !p.RequiresKey).Select(p => p.Name).ToList();

    public JobSearchService(SettingsService settings, ProfileService profile, JobDescriptionService jds, DocumentStore store, IAppLogger logger, SchedulerService? scheduler = null)
    {
        _settings = settings;
        _profile = profile;
        _jds = jds;
        _store = store;
        _logger = logger;
        Scheduler = scheduler;
        foreach (var provider in new IJobProvider[] { new RemotiveJobProvider(), new RemoteOkJobProvider(), new ArbeitnowJobProvider(), new UsaJobsProvider(), new AdzunaJobProvider(), new JSearchJobProvider() })
            _providers[provider.Name] = provider;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            _saved.AddRange(await _store.ListAsync<JobListing>(Kind, ct).ConfigureAwait(false));
            _initialized = true;
        }
        finally { _initGate.Release(); }
    }

    private JobProviderCredentials CredentialsFor(string provider)
    {
        var s = _settings.Current;
        var key = _settings.GetJobProviderKey(provider);
        if (provider.Equals("adzuna", StringComparison.OrdinalIgnoreCase) && key.Contains(':'))
        {
            var parts = key.Split(':', 2);
            return new JobProviderCredentials { AppId = string.IsNullOrWhiteSpace(s.AdzunaAppId) ? parts[0] : s.AdzunaAppId, ApiKey = parts[1] };
        }
        return new JobProviderCredentials { ApiKey = key, Email = s.UsaJobsEmail, AppId = s.AdzunaAppId };
    }

    public async Task<JobSearchOutcome> SearchAsync(JobSearchQuery? query = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        query ??= new JobSearchQuery();
        var outcome = new JobSearchOutcome();
        var profile = await _profile.GetAsync(ct).ConfigureAwait(false);
        var selected = (query.Providers is { Count: > 0 } ? query.Providers : new List<string> { "remotive", "remoteok", "arbeitnow" })
            .Select(p => p.Trim().ToLowerInvariant()).Distinct().Where(_providers.ContainsKey).ToList();
        if (selected.Count == 0) selected = new List<string> { "remotive", "remoteok", "arbeitnow" };

        var tasks = selected.Select(async name =>
        {
            try
            {
                var list = await _providers[name].SearchAsync(query, CredentialsFor(name), ct).ConfigureAwait(false);
                return (Name: name, Jobs: list, Error: (string?)null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.Log("WARN", $"Job provider '{name}' failed: {ex.Message}");
                return (Name: name, Jobs: (IReadOnlyList<JobListing>)Array.Empty<JobListing>(), Error: ex.Message);
            }
        }).ToList();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        var all = new List<JobListing>();
        foreach (var r in results)
        {
            outcome.ProvidersQueried.Add(r.Name);
            if (r.Error is not null) outcome.ProviderErrors[r.Name] = r.Error;
            all.AddRange(r.Jobs);
        }

        var filtered = all.Where(j => PassesFilters(j, query)).ToList();
        foreach (var job in filtered)
        {
            job.MatchScore = ComputeMatch(job, profile, query);
            job.Status = "new";
        }
        var deduped = filtered.GroupBy(j => (j.Provider.ToLowerInvariant(), j.ExternalId.Length > 0 ? j.ExternalId : j.Url.Length > 0 ? j.Url : j.Title + "|" + j.Company))
            .Select(g => g.OrderByDescending(j => j.MatchScore).First())
            .GroupBy(j => (j.Title.Trim().ToLowerInvariant(), j.Company.Trim().ToLowerInvariant(), j.Provider))
            .Select(g => g.First())
            .OrderByDescending(j => j.MatchScore).ThenByDescending(j => j.PostedAtUtc ?? DateTime.MinValue)
            .Take(Math.Clamp(query.Limit <= 0 ? 50 : query.Limit, 1, 200)).ToList();
        _lastResults.Clear();
        _lastResults.AddRange(deduped);
        outcome.Jobs = deduped;
        ResultsChanged?.Invoke();
        _logger.Log("INFO", $"Job search '{string.Join(" ", query.Keywords)}': {deduped.Count} result(s) from {outcome.ProvidersQueried.Count} provider(s)" + (outcome.ProviderErrors.Count > 0 ? $" ({outcome.ProviderErrors.Count} provider error(s))" : string.Empty) + ".");
        return outcome;
    }

    private static bool PassesFilters(JobListing job, JobSearchQuery query)
    {
        if (query.RemoteOnly && !job.Remote && !(job.Location + " " + job.Description).Contains("remote", StringComparison.OrdinalIgnoreCase)) return false;
        if (query.PostedWithinDays > 0 && job.PostedAtUtc.HasValue && job.PostedAtUtc.Value < DateTime.UtcNow.AddDays(-query.PostedWithinDays)) return false;
        if (query.SalaryMin is > 0)
        {
            var max = job.SalaryMax ?? job.SalaryMin;
            if (max.HasValue && max.Value > 0 && max.Value < query.SalaryMin.Value) return false;
        }
        if (!string.IsNullOrWhiteSpace(query.Location) && !job.Remote)
        {
            if (!(job.Location + " " + job.Description).Contains(query.Location!, StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (!string.IsNullOrWhiteSpace(query.Seniority))
        {
            var seniority = query.Seniority.ToLowerInvariant();
            var title = job.Title.ToLowerInvariant();
            if (seniority == "junior" && Regex.IsMatch(title, @"\b(senior|staff|principal|lead|director)\b")) return false;
            if (seniority is "staff" or "lead" && Regex.IsMatch(title, @"\b(intern|graduate|junior|entry)\b")) return false;
        }
        return true;
    }

    public static double ComputeMatch(JobListing job, UserProfile profile, JobSearchQuery query)
    {
        var keywords = query.Keywords.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim().ToLowerInvariant()).Distinct().ToList();
        var title = (job.Title ?? string.Empty).ToLowerInvariant();
        var body = ((job.Description ?? string.Empty) + " " + string.Join(" ", job.Tags ?? new List<string>()) + " " + (job.Company ?? string.Empty)).ToLowerInvariant();
        double titleScore, bodyScore;
        if (keywords.Count == 0)
        {
            titleScore = 0.5;
            bodyScore = 0.5;
        }
        else
        {
            titleScore = keywords.Count(k => title.Contains(k)) / (double)keywords.Count;
            bodyScore = keywords.Count(k => body.Contains(k)) / (double)keywords.Count;
        }
        var skills = (profile.Skills ?? new List<Skill>()).Select(s => s.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
        if (skills.Count == 0)
        {
            var resumeTokens = new HashSet<string>(TextUtils.Tokenize(profile.ResumeRaw ?? string.Empty), StringComparer.OrdinalIgnoreCase);
            skills = resumeTokens.Where(t => t.Length > 3).Take(20).ToList();
        }
        var skillScore = skills.Count == 0 ? 0.3 : Math.Min(1.0, skills.Count(s => body.Contains(s.ToLowerInvariant())) / (double)Math.Min(8, skills.Count));
        var recency = 0.5;
        if (job.PostedAtUtc.HasValue)
        {
            var days = Math.Max(0, (DateTime.UtcNow - job.PostedAtUtc.Value).TotalDays);
            recency = Math.Clamp(1.0 - days / 30.0, 0, 1);
        }
        var score = titleScore * 0.40 + bodyScore * 0.22 + skillScore * 0.26 + recency * 0.12;
        if (query.SalaryMin is > 0)
        {
            var best = job.SalaryMax ?? job.SalaryMin;
            if (best is > 0 && best.Value >= query.SalaryMin.Value) score += 0.05;
        }
        if (string.Equals(job.Company, profile.Preferences.Locations.FirstOrDefault(), StringComparison.OrdinalIgnoreCase)) score += 0.01;
        return Math.Round(Math.Clamp(score, 0, 1), 3);
    }

    public async Task<IReadOnlyList<JobListing>> SaveTopAsync(int top = 5, double minMatchScore = 0, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        top = Math.Clamp(top <= 0 ? 5 : top, 1, 50);
        var picks = _lastResults.Where(j => j.MatchScore >= minMatchScore).OrderByDescending(j => j.MatchScore).Take(top).ToList();
        foreach (var job in picks)
        {
            job.Status = "saved";
            var existing = _saved.FirstOrDefault(s => s.Id == job.Id || (s.Provider == job.Provider && s.ExternalId == job.ExternalId && s.ExternalId.Length > 0));
            if (existing is not null)
            {
                existing.MatchScore = job.MatchScore;
                existing.Status = "saved";
                await _store.SaveAsync(Kind, existing.Id, existing, ct).ConfigureAwait(false);
            }
            else
            {
                _saved.Add(job);
                await _store.SaveAsync(Kind, job.Id, job, ct).ConfigureAwait(false);
            }
        }
        ResultsChanged?.Invoke();
        return picks;
    }

    public JobListing? Get(string? idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias)) return null;
        var id = idOrAlias.Trim();
        if (id.Equals("latest_saved", StringComparison.OrdinalIgnoreCase) || id.Equals("saved", StringComparison.OrdinalIgnoreCase)) return _saved.OrderByDescending(j => j.MatchScore).FirstOrDefault() ?? _lastResults.FirstOrDefault();
        if (id.Equals("latest", StringComparison.OrdinalIgnoreCase) || id.Equals("last", StringComparison.OrdinalIgnoreCase)) return _lastResults.FirstOrDefault() ?? _saved.OrderByDescending(j => j.MatchScore).FirstOrDefault();
        return _saved.FirstOrDefault(j => j.Id == id || j.ExternalId == id) ?? _lastResults.FirstOrDefault(j => j.Id == id || j.ExternalId == id);
    }

    public async Task<JobListing?> SetStatusAsync(string? jobId, string status, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var job = Get(jobId);
        if (job is null) return null;
        job.Status = status;
        if (status is "saved" or "applied")
        {
            if (!_saved.Contains(job)) _saved.Add(job);
            await _store.SaveAsync(Kind, job.Id, job, ct).ConfigureAwait(false);
        }
        else if (status == "dismissed")
        {
            if (_saved.Remove(job)) await _store.DeleteAsync(Kind, job.Id, ct).ConfigureAwait(false);
            _lastResults.Remove(job);
        }
        ResultsChanged?.Invoke();
        return job;
    }

    public async Task<JobDescription> LoadIntoJdAsync(string? jobId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var job = Get(jobId) ?? throw new InvalidOperationException("No job listing found. Run a job search first or save a listing.");
        var raw = $"Title: {job.Title}\nCompany: {job.Company}\nLocation: {job.Location}\nRemote: {job.Remote}\n{(job.SalaryMin.HasValue || job.SalaryMax.HasValue ? $"Salary: {job.SalaryMin?.ToString("N0")}–{job.SalaryMax?.ToString("N0")} {job.Currency}\n" : string.Empty)}\n{job.Description}";
        var jd = await _jds.CreateAsync(job.Title, job.Company, raw, "job:" + job.Provider, job.Url, ct).ConfigureAwait(false);
        jd = await _jds.ParseAsync(jd.Id, ct).ConfigureAwait(false);
        jd = await _jds.MatchScoreAsync(jd.Id, ct).ConfigureAwait(false);
        await _jds.SkillGapsAsync(jd.Id, ct).ConfigureAwait(false);
        job.JdId = jd.Id;
        job.Status = "saved";
        if (!_saved.Contains(job)) _saved.Add(job);
        await _store.SaveAsync(Kind, job.Id, job, ct).ConfigureAwait(false);
        ResultsChanged?.Invoke();
        return jd;
    }

    public async Task<string> CompareAsync(IReadOnlyList<string>? jobIds = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        List<JobListing> jobs;
        if (jobIds is null || jobIds.Count == 0 || jobIds.Contains("saved", StringComparer.OrdinalIgnoreCase))
            jobs = _saved.OrderByDescending(j => j.MatchScore).Take(6).ToList();
        else
            jobs = jobIds.Select(Get).Where(j => j is not null).Select(j => j!).ToList();
        if (jobs.Count == 0) return "No saved jobs to compare. Run a job search and save the top matches first.";
        var sb = new StringBuilder("Saved job comparison (ranked by match score):\n");
        var rank = 1;
        foreach (var job in jobs.OrderByDescending(j => j.MatchScore))
        {
            sb.AppendLine($"{rank++}. {job.Title} @ {job.Company} — {job.MatchScore:P0} match");
            sb.AppendLine($"   {job.Provider} · {(string.IsNullOrWhiteSpace(job.Location) ? "Location n/a" : job.Location)}{(job.Remote ? " · Remote" : string.Empty)} · {(job.SalaryMin.HasValue || job.SalaryMax.HasValue ? $"{job.SalaryMin?.ToString("N0") ?? "?"}–{job.SalaryMax?.ToString("N0") ?? "?"} {job.Currency}" : "salary not listed")}");
            if (!string.IsNullOrWhiteSpace(job.Url)) sb.AppendLine("   " + job.Url);
            if (!string.IsNullOrWhiteSpace(job.JdId))
            {
                var jd = _jds.Get(job.JdId);
                if (jd is not null)
                {
                    var gaps = jd.SkillGaps.Where(g => !g.HasEvidence).Select(g => g.Skill).Take(4).ToList();
                    var strengths = jd.SkillGaps.Where(g => g.HasEvidence).Select(g => g.Skill).Take(5).ToList();
                    if (strengths.Count > 0) sb.AppendLine("   Strengths: " + string.Join(", ", strengths));
                    if (gaps.Count > 0) sb.AppendLine("   Gaps to prepare: " + string.Join(", ", gaps));
                }
            }
        }
        sb.AppendLine("\nTip: open a saved job into a JD to see exact skill gaps, prep plan and company research.");
        return sb.ToString().Trim();
    }

    public async Task<JobSearchSchedule> ScheduleAsync(string cron, double minMatchScore, JobSearchQuery? query = null, CancellationToken ct = default)
    {
        if (Scheduler is null) throw new InvalidOperationException("Scheduler service is not available.");
        if (!CronExpression.IsValid(cron)) throw new ArgumentException("Invalid cron expression: " + cron);
        query ??= new JobSearchQuery();
        if (query.Keywords.Count == 0) query.Keywords = (await _profile.GetAsync(ct).ConfigureAwait(false)).Preferences.Roles.ToList();
        var fields = new JsonObject
        {
            ["providers"] = new JsonArray(query.Providers.Select(p => (JsonNode?)p).ToArray()),
            ["keywords"] = new JsonArray(query.Keywords.Select(k => (JsonNode?)k).ToArray()),
            ["location"] = query.Location,
            ["remoteOnly"] = query.RemoteOnly,
            ["seniority"] = query.Seniority,
            ["salaryMin"] = query.SalaryMin,
            ["postedWithinDays"] = query.PostedWithinDays,
            ["limit"] = query.Limit
        };
        var plan = new ActionPlan
        {
            Intent = $"Scheduled job search: {string.Join(" ", query.Keywords)}",
            Explanation = $"Runs every cron '{cron}', saves the top 5 matches above {minMatchScore:P0} and notifies for strong matches.",
            Actions = new List<ActionSpec>
            {
                ActionSpec.Create("job_search", fields.Deserialize<Dictionary<string, object?>>(JsonDefaults.Options)),
                ActionSpec.Create("job_search_save", new { top = 5, minMatchScore })
            }
        };
        var schedule = new JobSearchSchedule { Cron = cron, MinMatchScore = minMatchScore, Query = query };
        var job = await Scheduler.ScheduleAsync(plan, new ScheduleSpec { Cron = cron }, ct).ConfigureAwait(false);
        schedule.NextRunUtc = job.DueUtc;
        return schedule;
    }
}
