using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public sealed class AutoAnswerResult
{
    public bool Answered { get; set; }
    public string Reason { get; set; } = string.Empty;
    public TranscriptionEntry? Entry { get; set; }
    public QuestionClassification? Classification { get; set; }
    public AnswerRecord? Answer { get; set; }
}

/// <summary>
/// Question-gated auto-answer. OFF by default. It only answers final transcript entries spoken by the
/// other party that (a) classify as questions addressed to the user with sufficient confidence and
/// (b) in interview mode are restricted to low-risk types (logistics / clarifying). Silent otherwise.
/// </summary>
public sealed class AutoAnswerEngine : IDisposable
{
    private static readonly (string Name, double Threshold)[] Levels =
    {
        ("low", 0.85), ("medium", 0.70), ("high", 0.55)
    };

    private readonly QuestionClassifierService _classifier;
    private readonly AnswerStrategyService _answers;
    private readonly TranscriptionService _transcription;
    private readonly VoiceService? _voice;
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private readonly Queue<string> _recentQuestions = new();
    private bool _attached;
    private int _inFlight;

    public event Action<AutoAnswerResult>? AutoAnswered;
    public event Action<string>? Skipped;

    public bool IsEnabled { get; private set; }
    public string Aggressiveness { get; private set; } = "medium";
    public bool SpeakAloud { get; private set; }
    public int AnsweredCount { get; private set; }
    public int SkippedCount { get; private set; }
    public string Mode { get; private set; } = "meeting";
    public DateTime? LastAnsweredUtc { get; private set; }
    public string LastSkipReason { get; private set; } = string.Empty;

    public string StatusText => IsEnabled ? $"ON ({Aggressiveness}, speak={(SpeakAloud ? "yes" : "no")}, mode={Mode})" : "OFF";

    public AutoAnswerEngine(QuestionClassifierService classifier, AnswerStrategyService answers, TranscriptionService transcription, VoiceService? voice, SettingsService settings, IAppLogger logger)
    {
        _classifier = classifier;
        _answers = answers;
        _transcription = transcription;
        _voice = voice;
        _settings = settings;
        _logger = logger;
    }

    public static double ThresholdFor(string? aggressiveness) =>
        Levels.FirstOrDefault(l => l.Name.Equals((aggressiveness ?? "medium").Trim().ToLowerInvariant(), StringComparison.OrdinalIgnoreCase)).Threshold;

    public void SetEnabled(bool enabled, string? aggressiveness = null, bool? speakAloud = null)
    {
        lock (_gate)
        {
            IsEnabled = enabled;
            if (!string.IsNullOrWhiteSpace(aggressiveness))
            {
                var level = aggressiveness!.Trim().ToLowerInvariant();
                Aggressiveness = Levels.Any(l => l.Name == level) ? level : "medium";
            }
            if (speakAloud.HasValue) SpeakAloud = speakAloud.Value;
            if (enabled && !_attached)
            {
                _transcription.EntryAdded += OnEntryAdded;
                _attached = true;
            }
            else if (!enabled && _attached)
            {
                _transcription.EntryAdded -= OnEntryAdded;
                _attached = false;
            }
        }
        _logger.Log("INFO", $"Auto-answer {StatusText}");
    }

    public void SetMode(string mode)
    {
        var normalized = (mode ?? "meeting").Trim().ToLowerInvariant();
        Mode = normalized.Contains("interview") ? "interview" : "meeting";
    }

    private void OnEntryAdded(TranscriptionEntry entry)
    {
        if (!IsEnabled || entry is null || !entry.IsFinal || entry.Speaker == "you") return;
        if (!string.IsNullOrWhiteSpace(entry.SessionId) && !string.IsNullOrWhiteSpace(_transcription.ActiveSessionId) && entry.SessionId != _transcription.ActiveSessionId && _transcription.IsRunning) return;
        if (Interlocked.Exchange(ref _inFlight, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try { await HandleEntryAsync(entry).ConfigureAwait(false); }
            catch (Exception ex) { _logger.Log("WARN", "Auto-answer failed", ex); }
            finally { Interlocked.Exchange(ref _inFlight, 0); }
        });
    }

    public async Task<AutoAnswerResult> HandleEntryAsync(TranscriptionEntry entry, CancellationToken ct = default)
    {
        var result = new AutoAnswerResult { Entry = entry };
        if (entry is null || string.IsNullOrWhiteSpace(entry.Text)) return Skip(result, "empty entry", silent: true);
        if (!IsEnabled) return Skip(result, "auto-answer is off", silent: true);
        if (!entry.IsFinal) return Skip(result, "partial transcript", silent: true);
        if (entry.Speaker == "you") return Skip(result, "own speech", silent: true);
        if (_settings.Current.DryRun) return Skip(result, "dry run", silent: true);

        var classification = await _classifier.ClassifyAsync(entry.Text, "transcript", ct).ConfigureAwait(false);
        result.Classification = classification;
        if (!classification.IsQuestion) return Skip(result, "not a question", silent: true);
        if (!classification.AddressedToUser) return Skip(result, "not addressed to the user", silent: true);
        var threshold = ThresholdFor(Aggressiveness);
        if (classification.Confidence < threshold) return Skip(result, $"confidence {classification.Confidence:0.00} below {threshold:0.00}", silent: true);
        if (Mode == "interview" && !QuestionTypes.IsAutoAnswerRestrictedTo(classification.QuestionType))
            return Skip(result, $"interview auto-answer restricted to low-risk types (got {classification.QuestionType})", silent: false);
        if (classification.QuestionType == QuestionTypes.SalaryNegotiation && Aggressiveness != "high")
            return Skip(result, "salary questions are not auto-answered below high aggressiveness", silent: false);

        var signature = Hashing.ShortHash(TextUtils.NormalizeWhitespace(entry.Text).ToLowerInvariant());
        lock (_gate)
        {
            if (_recentQuestions.Contains(signature)) return Skip(result, "duplicate question", silent: true);
        }

        var answer = await _answers.AnswerAsync(new AnswerRequest
        {
            QuestionText = entry.Text,
            Classification = classification,
            SessionId = entry.SessionId,
            ExtraContext = "Auto-answer: the other party just asked this question aloud."
        }, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(answer.Record.Text)) return Skip(result, "no answer generated", silent: false);

        lock (_gate)
        {
            _recentQuestions.Enqueue(signature);
            while (_recentQuestions.Count > 6) _recentQuestions.Dequeue();
            AnsweredCount++;
            LastAnsweredUtc = DateTime.UtcNow;
        }
        result.Answered = true;
        result.Answer = answer.Record;
        result.Reason = "answered";
        if (SpeakAloud && _voice is not null)
        {
            try { await _voice.SpeakAsync(answer.Record.Text, ct).ConfigureAwait(false); } catch (Exception ex) { _logger.Log("WARN", "Auto-answer speech failed", ex); }
        }
        try { AutoAnswered?.Invoke(result); } catch { }
        _logger.Log("INFO", $"Auto-answer ({classification.QuestionType}, {answer.Record.StrategyBadge}) answered in {Mode} mode.");
        return result;
    }

    private AutoAnswerResult Skip(AutoAnswerResult result, string reason, bool silent)
    {
        result.Answered = false;
        result.Reason = reason;
        if (!silent)
        {
            SkippedCount++;
            LastSkipReason = reason;
            _logger.Log("INFO", "Auto-answer skipped: " + reason);
            try { Skipped?.Invoke(reason); } catch { }
        }
        return result;
    }

    public void Dispose()
    {
        if (_attached)
        {
            _transcription.EntryAdded -= OnEntryAdded;
            _attached = false;
        }
    }
}
