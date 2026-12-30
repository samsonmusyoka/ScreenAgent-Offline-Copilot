using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public sealed class InterviewSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string JdId { get; set; } = "target";
    public string Persona { get; set; } = "hiring_manager";
    public bool Stealth { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }
}

/// <summary>Interview copilot flow: question watch, adaptive answers, follow-ups and a post-call review.</summary>
public sealed class InterviewFlowService
{
    private const string Kind = "interview_session";
    private readonly AnswerStrategyService _answers;
    private readonly QuestionClassifierService _classifier;
    private readonly FollowUpPredictorService _followUps;
    private readonly DocumentStore _store;
    private readonly IAppLogger _logger;
    private readonly ILlmClient _llm;
    private readonly object _gate = new();
    private bool _initialized;
    private bool _subscribed;
    private readonly List<InterviewReview> _reviews = new();

    public InterviewSession? ActiveSession { get; private set; }
    public bool WatchEnabled { get; private set; }
    public List<InterviewFeedItem> Feed { get; } = new();
    public IReadOnlyList<InterviewReview> Reviews => _reviews.OrderByDescending(r => r.CreatedAtUtc).ToList();
    public event Action<InterviewFeedItem>? ItemAdded;
    public event Action<InterviewSession?>? SessionChanged;

    public InterviewFlowService(AnswerStrategyService answers, QuestionClassifierService classifier, FollowUpPredictorService followUps, DocumentStore store, IAppLogger logger, ILlmClient llm)
    { _answers = answers; _classifier = classifier; _followUps = followUps; _store = store; _logger = logger; _llm = llm; }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        lock (_gate) { if (_initialized) return; _initialized = true; }
        _reviews.AddRange(await _store.ListAsync<InterviewReview>(Kind, ct).ConfigureAwait(false));
    }

    public async Task<InterviewSession> StartAsync(string jdId = "target", string persona = "hiring_manager", bool stealth = true, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (ActiveSession is { IsActive: true }) await EndAsync(ct).ConfigureAwait(false);
        ActiveSession = new InterviewSession { JdId = jdId, Persona = persona, Stealth = stealth };
        Feed.Clear();
        await _store.SaveAsync(Kind, ActiveSession.Id, ActiveSession, ct).ConfigureAwait(false);
        SessionChanged?.Invoke(ActiveSession);
        return ActiveSession;
    }

    public void SetWatch(bool enabled)
    {
        WatchEnabled = enabled;
        if (enabled && _answers is not null) { _answers.AnswerProduced -= OnAnswer; _answers.AnswerProduced += OnAnswer; _subscribed = true; }
        else if (_subscribed) { _answers.AnswerProduced -= OnAnswer; _subscribed = false; }
    }

    private void OnAnswer(AnswerRecord answer)
    {
        if (!WatchEnabled || answer.SessionId != "interview" && !string.IsNullOrEmpty(answer.SessionId)) return;
        var predicted = _followUps.PredictAsync(answer.Id, 4).GetAwaiter().GetResult();
        var item = new InterviewFeedItem { EntryId = answer.EntryId, Question = answer.Question, Classification = answer.Classification, AnswerId = answer.Id, AnswerText = answer.Text, StrategyBadge = answer.StrategyBadge, FollowUps = predicted.ToList() };
        lock (_gate) Feed.Insert(0, item);
        try { ItemAdded?.Invoke(item); } catch { }
    }

    public async Task<InterviewReview> EndAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        SetWatch(false);
        if (ActiveSession is null) return await ReviewAsync(ct: ct).ConfigureAwait(false);
        var session = ActiveSession;
        session.IsActive = false; session.EndedAtUtc = DateTime.UtcNow; ActiveSession = null;
        await _store.SaveAsync(Kind, session.Id, session, ct).ConfigureAwait(false);
        SessionChanged?.Invoke(null);
        return await ReviewAsync(session.Id, ct).ConfigureAwait(false);
    }

    public async Task<InterviewReview> ReviewAsync(string? sessionId = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var review = new InterviewReview { SessionId = sessionId ?? ActiveSession?.Id ?? string.Empty, Feed = Feed.ToList() };
        review.QuestionsAsked = Feed.Count; review.AnswersGiven = Feed.Count(i => !string.IsNullOrWhiteSpace(i.AnswerText));
        review.WeakAnswers = Feed.Where(i => i.Classification.Confidence < 0.65 || string.IsNullOrWhiteSpace(i.AnswerText)).Select(i => TextUtils.TruncateChars(i.Question, 160)).ToList();
        review.WeakTopics = Feed.Where(i => i.Classification.Difficulty >= 4).Select(i => i.Classification.QuestionType).Distinct().ToList();
        review.MissedFollowUps = Feed.SelectMany(i => i.FollowUps).Take(6).Select(f => f.Text).ToList();
        review.PracticeList = review.WeakTopics.Count > 0
            ? review.WeakTopics.Select(t => $"Practice 3 {t} answers using STAR/CARL and one real metric each.").ToList()
            : new List<string> { "Rehearse the opening summary and two strongest STAR stories out loud." };
        if (_llm.IsConfigured && Feed.Count > 0)
        {
            try
            {
                var reply = await _llm.CompleteAsync("Review this mock interview. Return JSON: {\"weakTopics\":[],\"weakAnswers\":[],\"practiceList\":[],\"summary\":\"\"}. Be concise, constructive and grounded in the supplied Q&A.", "Q&A:\n" + string.Join("\n", Feed.Take(20).Select(i => $"Q: {i.Question}\nA: {i.AnswerText}")), ct).ConfigureAwait(false);
                var obj = LlmJson.TryParseObject(reply);
                if (obj is not null)
                {
                    review.WeakTopics = ReadList(obj["weakTopics"]);
                    review.WeakAnswers = ReadList(obj["weakAnswers"]);
                    review.PracticeList = ReadList(obj["practiceList"]);
                }
            }
            catch (OperationCanceledException) { throw; } catch { }
        }
        _reviews.Add(review);
        await _store.SaveAsync(Kind, review.SessionId + "-review", review, ct).ConfigureAwait(false);
        return review;
    }

    private static List<string> ReadList(System.Text.Json.Nodes.JsonNode? node) => node is System.Text.Json.Nodes.JsonArray a ? a.Select(x => x?.ToString() ?? "").Where(s => s.Length > 0).ToList() : new();
    public void Dispose() { if (_subscribed) _answers.AnswerProduced -= OnAnswer; }
}
