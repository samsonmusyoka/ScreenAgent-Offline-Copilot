using System.Text.Json.Serialization;

namespace ScreenAgent.Core.Models;

public static class QuestionTypes
{
    public const string BehavioralStar = "behavioral_star";
    public const string BehavioralNonStar = "behavioral_non_star";
    public const string TechnicalCoding = "technical_coding";
    public const string TechnicalConceptual = "technical_conceptual";
    public const string TechnicalSystemDesign = "technical_system_design";
    public const string Situational = "situational";
    public const string CaseStudy = "case_study";
    public const string Competency = "competency";
    public const string CultureFit = "culture_fit";
    public const string SalaryNegotiation = "salary_negotiation";
    public const string Logistics = "logistics";
    public const string Brainteaser = "brainteaser";
    public const string ProductSense = "product_sense";
    public const string DataAnalysis = "data_analysis";
    public const string OpenEnded = "open_ended";
    public const string Clarifying = "clarifying";
    public const string General = "general";

    public static readonly string[] All =
    {
        BehavioralStar, BehavioralNonStar, TechnicalCoding, TechnicalConceptual, TechnicalSystemDesign,
        Situational, CaseStudy, Competency, CultureFit, SalaryNegotiation, Logistics, Brainteaser,
        ProductSense, DataAnalysis, OpenEnded, Clarifying, General
    };

    public static bool IsValid(string? value) => All.Contains(value);

    /// <summary>Interview mode auto-answer is restricted to these low-risk types by default.</summary>
    public static bool IsAutoAnswerRestrictedTo(string? type) => type is Logistics or Clarifying;
}

public static class ExpectedFormats
{
    public const string Star = "STAR";
    public const string Carl = "CARL";
    public const string ConciseBullet = "concise-bullet";
    public const string CodePlusExplanation = "code-plus-explanation";
    public const string Walkthrough = "walkthrough";
    public const string TradeOffDiscussion = "trade-off-discussion";
    public const string OneLiner = "one-liner";
    public const string StructuredAnswer = "structured-answer";

    public static readonly string[] All =
    {
        Star, Carl, ConciseBullet, CodePlusExplanation, Walkthrough, TradeOffDiscussion, OneLiner, StructuredAnswer
    };
}

public sealed class QuestionClassification
{
    public bool IsQuestion { get; set; }
    public bool AddressedToUser { get; set; }
    public string QuestionType { get; set; } = QuestionTypes.General;
    public List<string> TopicTags { get; set; } = new();
    public int Difficulty { get; set; } = 2;
    public string ExpectedFormat { get; set; } = ExpectedFormats.StructuredAnswer;
    public double Confidence { get; set; }
    public string Rationale { get; set; } = string.Empty;
    public bool ClassifiedByLlm { get; set; }
}

public sealed class ReferenceChunk
{
    public string DocumentId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public double Score { get; set; }
    public string ModeId { get; set; } = string.Empty;
}

public sealed class AnswerPlan
{
    public string Style { get; set; } = "structured-answer";
    public string Structure { get; set; } = string.Empty;
    public int LengthWords { get; set; } = 140;
    public string Tone { get; set; } = "confident, specific, grounded";
    public List<string> MustInclude { get; set; } = new();
    public List<string> MustAvoid { get; set; } = new();
    public List<string> FollowupHooks { get; set; } = new();
    public List<ReferenceChunk> ReferenceChunks { get; set; } = new();
    public List<string> SuggestedFollowups { get; set; } = new();
    public string QuestionType { get; set; } = string.Empty;
    public string ExpectedFormat { get; set; } = string.Empty;
    public bool GroundedInProfile { get; set; }
    public bool NeedsProfileData { get; set; }
    public bool StrategyHardCoded { get; set; } = true;
}

public sealed class AnswerOptions
{
    public string? EntryId { get; set; }
    public string? Text { get; set; }
    public string? ForceStrategy { get; set; }
    public int? MaxWords { get; set; }
    public string? Tone { get; set; }
    public bool Stealth { get; set; }
    public bool SpeakAloud { get; set; }
    public bool AutoType { get; set; }
    public string? Variation { get; set; }
    public string? Instruction { get; set; }
    public string? Language { get; set; }
    public string? SessionId { get; set; }
    public string? SurfaceType { get; set; }
    public string? ConversationContext { get; set; }
}

public sealed class Skill
{
    public string Name { get; set; } = string.Empty;
    public string Level { get; set; } = "intermediate";
    public double Years { get; set; }
    public string Context { get; set; } = string.Empty;
}

public sealed class Achievement
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Topic { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Metric { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
}

public sealed class StarStory
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    public string Text { get; set; } = string.Empty;
    public string Metrics { get; set; } = string.Empty;
}

public sealed class SalaryInfo
{
    public double? Current { get; set; }
    public double? TargetMin { get; set; }
    public double? TargetMax { get; set; }
    public string Currency { get; set; } = "USD";
    public bool Flexible { get; set; } = true;

    [JsonIgnore] public bool HasRange => TargetMin.HasValue || TargetMax.HasValue;
    [JsonIgnore] public string RangeText => HasRange
        ? $"{Currency} {TargetMin?.ToString("N0") ?? "?"}–{TargetMax?.ToString("N0") ?? "?"}"
        : string.Empty;
}

public sealed class JobPreferences
{
    public List<string> Roles { get; set; } = new();
    public string Remote { get; set; } = "remote";
    public List<string> Locations { get; set; } = new();
    public string Seniority { get; set; } = "senior";
}

public sealed class ProfileDocument
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "resume";
    public string Path { get; set; } = string.Empty;
    public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class UserProfile
{
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string LinkedIn { get; set; } = string.Empty;
    public string Headline { get; set; } = string.Empty;
    public string ResumeRaw { get; set; } = string.Empty;
    public List<string> ResumeBullets { get; set; } = new();
    public List<Skill> Skills { get; set; } = new();
    public List<Achievement> Achievements { get; set; } = new();
    public List<StarStory> Stories { get; set; } = new();
    public SalaryInfo Salary { get; set; } = new();
    public JobPreferences Preferences { get; set; } = new();
    public string Signature { get; set; } = string.Empty;
    public List<ProfileDocument> Documents { get; set; } = new();
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore] public bool HasResume => !string.IsNullOrWhiteSpace(ResumeRaw) || ResumeBullets.Count > 0 || Stories.Count > 0 || Skills.Count > 0;
    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "there" : Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? Name;
}

public sealed class ParsedJd
{
    public List<string> RequiredSkills { get; set; } = new();
    public List<string> NiceToHaveSkills { get; set; } = new();
    public List<string> Responsibilities { get; set; } = new();
    public List<string> Qualifications { get; set; } = new();
    public List<string> Keywords { get; set; } = new();
    public string Seniority { get; set; } = "mid";
    public string TeamSize { get; set; } = string.Empty;
    public List<string> InterviewProcessHints { get; set; } = new();
}

public sealed class SkillGap
{
    public string Skill { get; set; } = string.Empty;
    public bool HasEvidence { get; set; }
    public string Evidence { get; set; } = string.Empty;
    public string Recommendation { get; set; } = string.Empty;
    public bool IsRequired { get; set; } = true;
}

public sealed class JobDescription
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public string Source { get; set; } = "manual";
    public string Url { get; set; } = string.Empty;
    public string RawText { get; set; } = string.Empty;
    public ParsedJd Parsed { get; set; } = new();
    public double MatchScore { get; set; }
    public List<SkillGap> SkillGaps { get; set; } = new();
    public List<string> PrepPlan { get; set; } = new();
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ParsedAtUtc { get; set; }
    public bool IsTarget { get; set; }
    public string CompanyResearch { get; set; } = string.Empty;
}

public sealed class JobListing
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Provider { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public bool Remote { get; set; }
    public double? SalaryMin { get; set; }
    public double? SalaryMax { get; set; }
    public string Currency { get; set; } = "USD";
    public string Url { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTime? PostedAtUtc { get; set; }
    public List<string> Tags { get; set; } = new();
    public double MatchScore { get; set; }
    public string Status { get; set; } = "new"; // new | saved | dismissed | applied
    public DateTime RetrievedAtUtc { get; set; } = DateTime.UtcNow;
    public string? JdId { get; set; }
}

public sealed class JobSearchQuery
{
    public List<string> Providers { get; set; } = new() { "remotive", "remoteok", "arbeitnow" };
    public List<string> Keywords { get; set; } = new();
    public string Location { get; set; } = string.Empty;
    public bool RemoteOnly { get; set; } = true;
    public string Seniority { get; set; } = string.Empty;
    public double? SalaryMin { get; set; }
    public int PostedWithinDays { get; set; } = 14;
    public int Limit { get; set; } = 50;
}

public sealed class JobSearchOutcome
{
    public List<JobListing> Jobs { get; set; } = new();
    public Dictionary<string, string> ProviderErrors { get; set; } = new();
    public List<string> ProvidersQueried { get; set; } = new();
}

public sealed class JobSearchSchedule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Cron { get; set; } = "0 9 * * 1-5";
    public double MinMatchScore { get; set; } = 0.7;
    public JobSearchQuery Query { get; set; } = new();
    public DateTime? NextRunUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class InterviewFeedItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string EntryId { get; set; } = string.Empty;
    public string Question { get; set; } = string.Empty;
    public QuestionClassification Classification { get; set; } = new();
    public string AnswerId { get; set; } = string.Empty;
    public string AnswerText { get; set; } = string.Empty;
    public string StrategyBadge { get; set; } = string.Empty;
    public bool IsAutoAnswered { get; set; }
    public List<FollowUp> FollowUps { get; set; } = new();
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class InterviewReview
{
    public string SessionId { get; set; } = string.Empty;
    public string JdId { get; set; } = string.Empty;
    public string JdTitle { get; set; } = string.Empty;
    public int QuestionsAsked { get; set; }
    public int AnswersGiven { get; set; }
    public List<string> WeakTopics { get; set; } = new();
    public List<string> WeakAnswers { get; set; } = new();
    public List<string> MissedFollowUps { get; set; } = new();
    public List<string> PracticeList { get; set; } = new();
    public List<InterviewFeedItem> Feed { get; set; } = new();
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ModeProfile
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public List<string> ReferenceFiles { get; set; } = new();
    public string ResponseStyle { get; set; } = "concise and actionable";
    public bool BuiltIn { get; set; }
}

public sealed class KnowledgeDocument
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string Type { get; set; } = "txt";
    public string ModeId { get; set; } = "general";
    public List<string> Tags { get; set; } = new();
    public int ChunkCount { get; set; }
    public DateTime IngestedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class KnowledgeChunk
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DocumentId { get; set; } = string.Empty;
    public string DocumentTitle { get; set; } = string.Empty;
    public string ModeId { get; set; } = "general";
    public int Index { get; set; }
    public string Text { get; set; } = string.Empty;
    public float[] Embedding { get; set; } = Array.Empty<float>();
    public List<string> Tags { get; set; } = new();
}

public static class SupportedLanguages
{
    public static readonly (string Code, string Name)[] All =
    {
        ("en", "English"), ("es", "Spanish"), ("fr", "French"), ("de", "German"), ("pt", "Portuguese"),
        ("it", "Italian"), ("nl", "Dutch"), ("pl", "Polish"), ("ru", "Russian"), ("uk", "Ukrainian"),
        ("tr", "Turkish"), ("ar", "Arabic"), ("he", "Hebrew"), ("hi", "Hindi"), ("bn", "Bengali"),
        ("id", "Indonesian"), ("vi", "Vietnamese"), ("th", "Thai"), ("ja", "Japanese"), ("ko", "Korean"), ("zh", "Chinese")
    };

    public static string NameOf(string? code) =>
        All.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase)).Name ?? "English";
}
