using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public interface IJobProvider
{
    string Name { get; }
    bool RequiresKey { get; }
    Task<IReadOnlyList<JobListing>> SearchAsync(JobSearchQuery query, JobProviderCredentials credentials, CancellationToken ct);
}

public sealed class JobProviderCredentials
{
    public string ApiKey { get; set; } = string.Empty;
    public string AppId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
}

internal static class JobProviderHelpers
{
    public static async Task<JsonNode?> GetJsonAsync(HttpClient http, string url, Action<HttpRequestMessage>? configure, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        configure?.Invoke(request);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonNode.Parse(text);
    }

    public static string Text(JsonNode? obj, string name) => obj?[name]?.ToString() ?? string.Empty;

    public static double? Number(JsonNode? obj, string name)
    {
        var node = obj?[name];
        if (node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
        }
        return null;
    }

    public static string StripHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = Regex.Replace(html, @"<(script|style)[^>]*>.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<li[^>]*>", " • ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<(br|/p|/div|/h\d)[^>]*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n\s*\n+", "\n");
        return text.Trim();
    }

    public static (double? Min, double? Max) ParseSalary(string? salary)
    {
        if (string.IsNullOrWhiteSpace(salary)) return (null, null);
        var numbers = Regex.Matches(salary, @"\d[\d,\.]*").Select(m => m.Value.Replace(",", string.Empty)).Select(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0).Where(d => d > 0).ToList();
        if (numbers.Count == 0) return (null, null);
        var isK = Regex.IsMatch(salary, @"\bk\b|k-|k–|\$k", RegexOptions.IgnoreCase) || numbers.Max() < 1000;
        if (isK) numbers = numbers.Select(n => n * 1000).ToList();
        return numbers.Count == 1 ? (numbers[0], numbers[0]) : (numbers.Min(), numbers.Max());
    }

    public static bool KeywordsMatch(string haystack, IReadOnlyList<string> keywords, out double ratio)
    {
        ratio = 0;
        if (keywords.Count == 0) { ratio = 0.5; return true; }
        var lower = haystack.ToLowerInvariant();
        var hits = keywords.Count(k => !string.IsNullOrWhiteSpace(k) && lower.Contains(k.ToLowerInvariant()));
        ratio = hits / (double)keywords.Count;
        return hits > 0;
    }

    public static DateTime? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;
    }
}

public sealed class RemotiveJobProvider : IJobProvider
{
    public string Name => "remotive";
    public bool RequiresKey => false;

    public async Task<IReadOnlyList<JobListing>> SearchAsync(JobSearchQuery query, JobProviderCredentials credentials, CancellationToken ct)
    {
        var search = Uri.EscapeDataString(string.Join(" ", query.Keywords.Take(4)));
        var url = "https://remotive.com/api/remote-jobs?limit=100" + (search.Length > 0 ? "&search=" + search : string.Empty);
        var json = await JobProviderHelpers.GetJsonAsync(new HttpClient(), url, null, ct).ConfigureAwait(false);
        var jobs = new List<JobListing>();
        if (json?["jobs"] is not JsonArray arr) return jobs;
        foreach (var item in arr)
        {
            var id = JobProviderHelpers.Text(item, "id");
            var title = JobProviderHelpers.Text(item, "title");
            if (title.Length == 0) continue;
            var salary = JobProviderHelpers.ParseSalary(JobProviderHelpers.Text(item, "salary"));
            jobs.Add(new JobListing
            {
                Provider = Name,
                ExternalId = id,
                Title = title,
                Company = JobProviderHelpers.Text(item, "company_name"),
                Location = JobProviderHelpers.Text(item, "candidate_required_location"),
                Remote = true,
                SalaryMin = salary.Min,
                SalaryMax = salary.Max,
                Url = JobProviderHelpers.Text(item, "url"),
                Description = JobProviderHelpers.StripHtml(JobProviderHelpers.Text(item, "description")),
                PostedAtUtc = JobProviderHelpers.ParseDate(JobProviderHelpers.Text(item, "publication_date")),
                Tags = (item?["tags"] as JsonArray)?.Select(t => t?.ToString() ?? string.Empty).Where(t => t.Length > 0).ToList() ?? new List<string>()
            });
        }
        return jobs;
    }
}

public sealed class RemoteOkJobProvider : IJobProvider
{
    public string Name => "remoteok";
    public bool RequiresKey => false;

    public async Task<IReadOnlyList<JobListing>> SearchAsync(JobSearchQuery query, JobProviderCredentials credentials, CancellationToken ct)
    {
        var json = await JobProviderHelpers.GetJsonAsync(new HttpClient(), "https://remoteok.com/api", null, ct).ConfigureAwait(false);
        var jobs = new List<JobListing>();
        if (json is not JsonArray arr) return jobs;
        foreach (var item in arr)
        {
            if (item is not JsonObject) continue;
            var title = JobProviderHelpers.Text(item, "position");
            if (title.Length == 0) continue;
            var tags = (item["tags"] as JsonArray)?.Select(t => t?.ToString() ?? string.Empty).Where(t => t.Length > 0).ToList() ?? new List<string>();
            var description = JobProviderHelpers.StripHtml(JobProviderHelpers.Text(item, "description"));
            if (!JobProviderHelpers.KeywordsMatch(title + " " + string.Join(" ", tags) + " " + description, query.Keywords, out _)) continue;
            var epoch = JobProviderHelpers.Number(item, "epoch");
            jobs.Add(new JobListing
            {
                Provider = Name,
                ExternalId = JobProviderHelpers.Text(item, "id"),
                Title = title,
                Company = JobProviderHelpers.Text(item, "company"),
                Location = JobProviderHelpers.Text(item, "location"),
                Remote = true,
                SalaryMin = JobProviderHelpers.Number(item, "salary_min"),
                SalaryMax = JobProviderHelpers.Number(item, "salary_max"),
                Url = JobProviderHelpers.Text(item, "url"),
                Description = description,
                PostedAtUtc = epoch.HasValue ? DateTimeOffset.FromUnixTimeSeconds((long)epoch.Value).UtcDateTime : JobProviderHelpers.ParseDate(JobProviderHelpers.Text(item, "date")),
                Tags = tags
            });
        }
        return jobs;
    }
}

public sealed class ArbeitnowJobProvider : IJobProvider
{
    public string Name => "arbeitnow";
    public bool RequiresKey => false;

    public async Task<IReadOnlyList<JobListing>> SearchAsync(JobSearchQuery query, JobProviderCredentials credentials, CancellationToken ct)
    {
        var json = await JobProviderHelpers.GetJsonAsync(new HttpClient(), "https://www.arbeitnow.com/api/job-board-api", null, ct).ConfigureAwait(false);
        var jobs = new List<JobListing>();
        if (json?["data"] is not JsonArray arr) return jobs;
        foreach (var item in arr)
        {
            var title = JobProviderHelpers.Text(item, "title");
            if (title.Length == 0) continue;
            var tags = (item?["tags"] as JsonArray)?.Select(t => t?.ToString() ?? string.Empty).Where(t => t.Length > 0).ToList() ?? new List<string>();
            var description = JobProviderHelpers.StripHtml(JobProviderHelpers.Text(item, "description"));
            var remote = item?["remote"] is JsonValue rv && rv.TryGetValue<bool>(out var rb) && rb;
            if (!JobProviderHelpers.KeywordsMatch(title + " " + string.Join(" ", tags) + " " + description, query.Keywords, out _)) continue;
            var epoch = JobProviderHelpers.Number(item, "created_at");
            jobs.Add(new JobListing
            {
                Provider = Name,
                ExternalId = JobProviderHelpers.Text(item, "slug"),
                Title = title,
                Company = JobProviderHelpers.Text(item, "company_name"),
                Location = JobProviderHelpers.Text(item, "location"),
                Remote = remote,
                Url = JobProviderHelpers.Text(item, "url"),
                Description = description,
                PostedAtUtc = epoch.HasValue ? DateTimeOffset.FromUnixTimeSeconds((long)epoch.Value).UtcDateTime : null,
                Tags = tags
            });
        }
        return jobs;
    }
}

public sealed class UsaJobsProvider : IJobProvider
{
    public string Name => "usajobs";
    public bool RequiresKey => true;

    public async Task<IReadOnlyList<JobListing>> SearchAsync(JobSearchQuery query, JobProviderCredentials credentials, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.ApiKey) || string.IsNullOrWhiteSpace(credentials.Email))
            throw new InvalidOperationException("USAJobs needs an API key and the email registered with data.usajobs.gov.");
        var keyword = Uri.EscapeDataString(string.Join(" ", query.Keywords.Take(4)));
        var url = $"https://data.usajobs.gov/api/search?Keyword={keyword}&ResultsPerPage=50";
        if (!string.IsNullOrWhiteSpace(query.Location)) url += "&LocationName=" + Uri.EscapeDataString(query.Location);
        var json = await JobProviderHelpers.GetJsonAsync(new HttpClient(), url, req =>
        {
            req.Headers.TryAddWithoutValidation("Host", "data.usajobs.gov");
            req.Headers.TryAddWithoutValidation("User-Agent", credentials.Email);
            req.Headers.TryAddWithoutValidation("Authorization-Key", credentials.ApiKey);
        }, ct).ConfigureAwait(false);
        var jobs = new List<JobListing>();
        if (json?["SearchResult"]?["SearchResultItems"] is not JsonArray arr) return jobs;
        foreach (var wrapper in arr)
        {
            var d = wrapper?["MatchedObjectDescriptor"];
            if (d is null) continue;
            var title = JobProviderHelpers.Text(d, "PositionTitle");
            if (title.Length == 0) continue;
            var remuneration = d["PositionRemuneration"] as JsonArray;
            var pay = remuneration?.FirstOrDefault();
            double? min = JobProviderHelpers.Number(pay, "MinimumRange"), max = JobProviderHelpers.Number(pay, "MaximumRange");
            var locations = (d["PositionLocation"] as JsonArray)?.Select(l => JobProviderHelpers.Text(l, "LocationName")).Where(l => l.Length > 0).Take(3).ToList() ?? new List<string>();
            jobs.Add(new JobListing
            {
                Provider = Name,
                ExternalId = JobProviderHelpers.Text(d, "PositionID"),
                Title = title,
                Company = JobProviderHelpers.Text(d, "OrganizationName"),
                Location = string.Join("; ", locations),
                Remote = locations.Any(l => l.Contains("remote", StringComparison.OrdinalIgnoreCase)),
                SalaryMin = min, SalaryMax = max, Currency = "USD",
                Url = JobProviderHelpers.Text(d, "PositionURI"),
                Description = JobProviderHelpers.StripHtml(JobProviderHelpers.Text(d?["UserArea"]?["Details"], "JobSummary") + "\n" + JobProviderHelpers.Text(d?["UserArea"]?["Details"], "Requirements")),
                PostedAtUtc = JobProviderHelpers.ParseDate(JobProviderHelpers.Text(d, "PublicationStartDate"))
            });
        }
        return jobs;
    }
}

public sealed class AdzunaJobProvider : IJobProvider
{
    public string Name => "adzuna";
    public bool RequiresKey => true;

    public async Task<IReadOnlyList<JobListing>> SearchAsync(JobSearchQuery query, JobProviderCredentials credentials, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.AppId) || string.IsNullOrWhiteSpace(credentials.ApiKey))
            throw new InvalidOperationException("Adzuna needs an App ID and App Key (stored as 'appId:appKey').");
        var what = Uri.EscapeDataString(string.Join(" ", query.Keywords.Take(4)));
        var country = "us";
        var url = $"https://api.adzuna.com/v1/api/jobs/{country}/search/1?app_id={Uri.EscapeDataString(credentials.AppId)}&app_key={Uri.EscapeDataString(credentials.ApiKey)}&results_per_page=50&what={what}";
        if (!string.IsNullOrWhiteSpace(query.Location)) url += "&where=" + Uri.EscapeDataString(query.Location);
        var json = await JobProviderHelpers.GetJsonAsync(new HttpClient(), url, null, ct).ConfigureAwait(false);
        var jobs = new List<JobListing>();
        if (json?["results"] is not JsonArray arr) return jobs;
        foreach (var item in arr)
        {
            var title = JobProviderHelpers.Text(item, "title");
            if (title.Length == 0) continue;
            jobs.Add(new JobListing
            {
                Provider = Name,
                ExternalId = JobProviderHelpers.Text(item, "id"),
                Title = title,
                Company = JobProviderHelpers.Text(item?["company"], "display_name"),
                Location = JobProviderHelpers.Text(item?["location"], "display_name"),
                Remote = (title + " " + JobProviderHelpers.Text(item, "description")).Contains("remote", StringComparison.OrdinalIgnoreCase),
                SalaryMin = JobProviderHelpers.Number(item, "salary_min"),
                SalaryMax = JobProviderHelpers.Number(item, "salary_max"),
                Currency = "USD",
                Url = JobProviderHelpers.Text(item, "redirect_url"),
                Description = JobProviderHelpers.StripHtml(JobProviderHelpers.Text(item, "description")),
                PostedAtUtc = JobProviderHelpers.ParseDate(JobProviderHelpers.Text(item, "created"))
            });
        }
        return jobs;
    }
}

public sealed class JSearchJobProvider : IJobProvider
{
    public string Name => "jsearch";
    public bool RequiresKey => true;

    public async Task<IReadOnlyList<JobListing>> SearchAsync(JobSearchQuery query, JobProviderCredentials credentials, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.ApiKey))
            throw new InvalidOperationException("JSearch needs a RapidAPI key.");
        var q = Uri.EscapeDataString(string.Join(" ", query.Keywords.Take(4)) + (string.IsNullOrWhiteSpace(query.Location) ? " remote" : " in " + query.Location));
        var url = $"https://jsearch.p.rapidapi.com/search?query={q}&page=1&num_pages=1&date_posted=week";
        var json = await JobProviderHelpers.GetJsonAsync(new HttpClient(), url, req =>
        {
            req.Headers.TryAddWithoutValidation("X-RapidAPI-Key", credentials.ApiKey);
            req.Headers.TryAddWithoutValidation("X-RapidAPI-Host", "jsearch.p.rapidapi.com");
        }, ct).ConfigureAwait(false);
        var jobs = new List<JobListing>();
        if (json?["data"] is not JsonArray arr) return jobs;
        foreach (var item in arr)
        {
            var title = JobProviderHelpers.Text(item, "job_title");
            if (title.Length == 0) continue;
            var city = JobProviderHelpers.Text(item, "job_city");
            var country = JobProviderHelpers.Text(item, "job_country");
            jobs.Add(new JobListing
            {
                Provider = Name,
                ExternalId = JobProviderHelpers.Text(item, "job_id"),
                Title = title,
                Company = JobProviderHelpers.Text(item, "employer_name"),
                Location = string.Join(", ", new[] { city, country }.Where(s => s.Length > 0)),
                Remote = item?["job_is_remote"] is JsonValue rv && rv.TryGetValue<bool>(out var rb) && rb,
                SalaryMin = JobProviderHelpers.Number(item, "job_min_salary"),
                SalaryMax = JobProviderHelpers.Number(item, "job_max_salary"),
                Currency = string.IsNullOrWhiteSpace(JobProviderHelpers.Text(item, "job_salary_currency")) ? "USD" : JobProviderHelpers.Text(item, "job_salary_currency"),
                Url = JobProviderHelpers.Text(item, "job_apply_link"),
                Description = JobProviderHelpers.Text(item, "job_description"),
                PostedAtUtc = JobProviderHelpers.ParseDate(JobProviderHelpers.Text(item, "job_posted_at_datetime_utc")),
                Tags = (item?["job_required_skills"] as JsonArray)?.Select(t => t?.ToString() ?? string.Empty).Where(t => t.Length > 0).ToList() ?? new List<string>()
            });
        }
        return jobs;
    }
}
