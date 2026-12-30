using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public sealed class AutoTypeExecutionResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public PreparedAnswer? Prepared { get; set; }
}

public sealed class AutoTypeSendResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string UndoToken { get; set; } = string.Empty;
    public string SurfaceId { get; set; } = string.Empty;
}

/// <summary>Self-driving, policy-gated auto-type pipeline with confirmation, snapshots, undo, duplicate guards and verified sending.</summary>
public sealed class AutoTypeOrchestrator : IDisposable
{
    private const string LogKind = "autotype_log";
    private const string SnapshotKind = "autotype_snapshot";
    private static readonly Regex PiiEmail = new(@"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PiiPhone = new(@"(?:\+?\d{1,3}[\s.\-]?)?(?:\(?\d{3}\)?[\s.\-]?)\d{3}[\s.\-]?\d{4}");
    private static readonly Regex PiiSsn = new(@"\b\d{3}-\d{2}-\d{4}\b");
    private static readonly Regex PiiCard = new(@"\b(?:\d[ \-]?){13,19}\b");
    private static readonly Regex PiiIban = new(@"\b[A-Z]{2}\d{2}[A-Z0-9]{10,30}\b", RegexOptions.IgnoreCase);
    private static readonly (string Canonical, string[] Aliases)[] AppAliases =
    {
        ("Gmail", new[] { "gmail", "mail.google" }), ("Outlook", new[] { "outlook", "olk" }), ("Slack", new[] { "slack" }),
        ("Microsoft Teams", new[] { "teams", "ms-teams", "microsoft teams" }), ("WhatsApp", new[] { "whatsapp" }), ("Telegram", new[] { "telegram" }),
        ("Discord", new[] { "discord" }), ("Intercom", new[] { "intercom" }), ("Zendesk", new[] { "zendesk" }),
        ("VS Code", new[] { "vs code", "vscode", "code" }), ("Cursor", new[] { "cursor" }),
        ("Windows Terminal", new[] { "terminal", "windows terminal", "cmd", "powershell", "pwsh" }),
        ("Chrome", new[] { "chrome" }), ("Edge", new[] { "edge", "msedge" }), ("GitHub", new[] { "github" }), ("LinkedIn", new[] { "linkedin" })
    };

    private readonly SettingsService _settings;
    private readonly SafetyGuard _safety;
    private readonly QuestionSurfaceDetector _detector;
    private readonly AnswerStrategyService _answers;
    private readonly IInputSimulator _input;
    private readonly IScreenCaptureService _screen;
    private readonly DocumentStore _store;
    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, PreparedAnswer> _prepared = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AutoTypeSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AutoTypeLogEntry> _log = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private Timer? _watchTimer;
    private bool _watchEnabled;
    private List<string>? _watchAllowlist;
    private int _watchBusy;
    private bool _initialized;
    private string _lastWatchSignature = string.Empty;
    private DateTime _lastWatchAtUtc;

    public event Action<AutoTypePreparedEvent>? Prepared;
    public event Action? StateChanged;
    public event Action<PreparedAnswer>? Executed;
    public event Action<PreparedAnswer>? Sent;
    public event Action<AutoTypeUndoResult>? Undone;
    public event Action<string>? Blocked;
    public event Action<string>? ModeChanged;
    public event Action<AutoTypeLogEntry>? LogAdded;

    public AutoTypeOrchestrator(SettingsService settings, SafetyGuard safety, QuestionSurfaceDetector detector, AnswerStrategyService answers,
        IInputSimulator input, IScreenCaptureService screen, DocumentStore store, IAppLogger logger)
    {
        _settings = settings; _safety = safety; _detector = detector; _answers = answers;
        _input = input; _screen = screen; _store = store; _logger = logger;
    }

    public string GlobalMode => AutoTypeModes.Normalize(_settings.Current.AutoType.GlobalMode);
    public bool WatchEnabled => _watchEnabled;
    public string StatusPillText
    {
        get
        {
            var s = _settings.Current.AutoType;
            var mode = AutoTypeModes.Normalize(s.GlobalMode);
            var head = s.Panic ? "Auto-type: PANIC (off)" : "Auto-type: " + AutoTypeModes.Label(mode);
            var p = GetPrepared("latest");
            if (p is null) return head;
            if (p.Blocked) return $"{head} · blocked: {TextUtils.TruncateChars(p.BlockedReason, 60)}";
            if (p.Cancelled) return head;
            if (p.Sent) return $"{head} · sent to {p.App}";
            if (p.Executed) return $"{head} · typed in {p.App} (undo available)";
            return $"{head} · {(p.NeedsConfirm ? "awaiting confirmation" : "ready")} for {p.App}";
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await _detector.InitializeAsync(ct).ConfigureAwait(false);
            try
            {
                _log.AddRange((await _store.ListAsync<AutoTypeLogEntry>(LogKind, ct).ConfigureAwait(false)).OrderBy(e => e.AtUtc));
                foreach (var s in await _store.ListAsync<AutoTypeSnapshot>(SnapshotKind, ct).ConfigureAwait(false)) _snapshots[s.UndoToken] = s;
            }
            catch (Exception ex) { _logger.Log("WARN", "Auto-type history could not be loaded", ex); }
            _initialized = true;
        }
        finally { _initGate.Release(); }
    }

    public PreparedAnswer? GetPrepared(string? undoToken)
    {
        lock (_gate)
        {
            if (_prepared.Count == 0) return null;
            if (IsLatest(undoToken))
                return _prepared.Values.Where(p => !p.Cancelled).OrderBy(p => p.CreatedAtUtc).LastOrDefault()
                    ?? _prepared.Values.OrderBy(p => p.CreatedAtUtc).Last();
            return _prepared.TryGetValue(undoToken!, out var p) ? p : null;
        }
    }

    private static bool IsLatest(string? value) => string.IsNullOrWhiteSpace(value) || value is "latest" or "last";
    public static string NormalizeAppKey(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0 || value == "*") return value;
        var lower = value.ToLowerInvariant().Replace(".exe", string.Empty);
        foreach (var (canonical, aliases) in AppAliases)
            if (aliases.Any(a => lower == a || (a.Length >= 4 && lower.Contains(a, StringComparison.OrdinalIgnoreCase)))) return canonical;
        return value;
    }
    private static bool AppEquals(string? a, string? b) => NormalizeAppKey(a).Equals(NormalizeAppKey(b), StringComparison.OrdinalIgnoreCase);
    private static bool MatchesApp(string entry, QuestionSurface surface) =>
        entry == "*" || AppEquals(entry, surface.App) || AppEquals(entry, surface.ProcessName) ||
        (entry.Length >= 4 && (surface.App.Contains(entry, StringComparison.OrdinalIgnoreCase) || (surface.ProcessName ?? "").Contains(entry, StringComparison.OrdinalIgnoreCase)));

    public AutoTypePolicyResolution ResolvePolicy(QuestionSurface surface)
    {
        var s = _settings.Current.AutoType;
        var hard = surface.IsHardBlocked ? (string.IsNullOrWhiteSpace(surface.HardBlockReason) ? "hard block: protected surface" : surface.HardBlockReason) : null;
        hard ??= AutoTypeBlocklist.MatchField(string.Join(" ", (surface.Labels ?? new List<string>()).Append(surface.Placeholder).Append(surface.CurrentValue)));
        hard ??= AutoTypeBlocklist.MatchProcess(surface.ProcessName, surface.WindowTitle);
        hard ??= AutoTypeBlocklist.MatchSurface((surface.App ?? "") + " " + surface.WindowTitle);
        if (surface.IsPassword && hard is null) hard = "hard block: password field";
        var result = new AutoTypePolicyResolution { Source = "hard_block" };
        if (hard is not null) { result.EffectiveMode = AutoTypeModes.Off; result.HardBlocked = true; result.Reason = hard; return result; }
        if (s.Panic) { result.EffectiveMode = AutoTypeModes.Off; result.Source = "panic"; result.Reason = "Auto-type panic is active; reset panic to re-enable."; return result; }
        if (s.Denylist.Any(e => MatchesApp(e, surface))) { result.EffectiveMode = AutoTypeModes.Off; result.Source = "denylist"; result.Reason = $"{surface.App} is on the auto-type denylist."; return result; }
        if (s.Allowlist.Count > 0 && !s.Allowlist.Any(e => MatchesApp(e, surface))) { result.EffectiveMode = AutoTypeModes.Off; result.Source = "allowlist"; result.Reason = $"{surface.App} is not on the auto-type allowlist."; return result; }

        AutoTypeAppPolicy? policy = null;
        foreach (var kv in s.PerAppPolicies)
            if (AppEquals(kv.Key, surface.App) || MatchesApp(kv.Key, surface)) { policy = kv.Value; break; }
        var mode = policy is not null ? AutoTypeModes.Normalize(policy.Mode) : GlobalMode;
        if (!AutoTypeModes.IsValid(mode)) mode = AutoTypeModes.AutoDraft;
        result.Source = policy is not null ? "app" : "global";
        result.Policy = policy is null ? new AutoTypeAppPolicy { App = surface.App, Mode = mode, Wpm = s.Wpm, TypoRate = s.TypoRate } : new AutoTypeAppPolicy
        {
            App = policy.App, Mode = policy.Mode, SendAfterType = policy.SendAfterType, Wpm = policy.Wpm, TypoRate = policy.TypoRate,
            AllowCodeAutoType = policy.AllowCodeAutoType, UnattendedAcknowledged = policy.UnattendedAcknowledged, FirstSendConfirmed = policy.FirstSendConfirmed
        };
        var sendAfter = mode == AutoTypeModes.AutoSend && (policy?.SendAfterType ?? s.SendAfterTypeDefault);
        var notes = new List<string>();
        if (surface.SurfaceType == SurfaceTypes.SearchBox) { mode = AutoTypeModes.Off; notes.Add("Search boxes are not answer surfaces."); }
        if (surface.IsTerminal)
        {
            sendAfter = false;
            if (mode is AutoTypeModes.AutoDraft or AutoTypeModes.AutoSend) mode = AutoTypeModes.Confirm;
            notes.Add("Terminal surfaces require confirmation every time and never auto-send (Enter is never pressed).");
        }
        if (surface.IsCodeEditor)
        {
            sendAfter = false;
            if (!(policy?.AllowCodeAutoType ?? false)) { if (mode is AutoTypeModes.Confirm or AutoTypeModes.AutoDraft or AutoTypeModes.AutoSend) mode = AutoTypeModes.Suggest; notes.Add("Code auto-type is not enabled for this app — suggestion only."); }
        }
        var hasSend = surface.HasSendControl && surface.SendControlBounds is { IsEmpty: false };
        var sendAllowed = mode == AutoTypeModes.AutoSend && sendAfter && hasSend && !surface.IsTerminal && !surface.IsCodeEditor;
        if (mode == AutoTypeModes.AutoSend && !sendAllowed) notes.Add(hasSend ? "Auto-send is not enabled for this app/mode." : "Auto-send blocked: no verified send control.");
        result.EffectiveMode = mode;
        result.Policy.Mode = mode;
        result.AllowedToType = mode is AutoTypeModes.Confirm or AutoTypeModes.AutoDraft or AutoTypeModes.AutoSend;
        result.SendAllowed = sendAllowed; result.SendAfterType = sendAllowed;
        result.RequiresFirstSendConfirm = sendAllowed && !(policy?.FirstSendConfirmed ?? false);
        result.Reason = notes.Count > 0 ? string.Join(" ", notes) : mode switch
        {
            AutoTypeModes.Off => "Auto-type is off.", AutoTypeModes.Suggest => "Suggest-only mode: no typing.",
            AutoTypeModes.Confirm => "Confirmation required before typing.", AutoTypeModes.AutoSend => "Auto-send configured with verified send control.", _ => "Auto-draft configured (never sends)."
        };
        return result;
    }

    public async Task<string> SetGlobalModeAsync(string mode, CancellationToken ct = default)
    {
        var normalized = AutoTypeModes.IsValid(mode) ? AutoTypeModes.Normalize(mode) : AutoTypeModes.AutoDraft;
        _settings.Update(s => s.AutoType.GlobalMode = normalized);
        if (normalized == AutoTypeModes.Off) lock (_gate) foreach (var p in _prepared.Values.Where(p => !p.Executed && !p.Cancelled)) p.Cancelled = true;
        await LogAsync(null, "mode", "Global mode set to " + AutoTypeModes.Label(normalized), decision: normalized, ct: ct).ConfigureAwait(false);
        ModeChanged?.Invoke(normalized); StateChanged?.Invoke();
        return normalized;
    }
    public async Task<string> CycleModeAsync(CancellationToken ct = default) => await SetGlobalModeAsync(AutoTypeModes.Cycle(GlobalMode), ct).ConfigureAwait(false);

    public Task<AutoTypeAppPolicy?> SetAppPolicyAsync(string app, string? mode = null, bool? sendAfterType = null, bool? allowCodeAutoType = null, bool? unattendedAcknowledged = null, CancellationToken ct = default)
    {
        if (app == "*")
        {
            if (mode is not null && AutoTypeModes.IsValid(mode)) _settings.Update(s => s.AutoType.GlobalMode = AutoTypeModes.Normalize(mode));
            if (sendAfterType.HasValue) _settings.Update(s =>
            {
                s.AutoType.SendAfterTypeDefault = sendAfterType.Value;
                if (!sendAfterType.Value) foreach (var kv in s.AutoType.PerAppPolicies)
                {
                    kv.Value.SendAfterType = false;
                    if (kv.Value.Mode == AutoTypeModes.AutoSend) kv.Value.Mode = AutoTypeModes.AutoDraft;
                }
            });
            StateChanged?.Invoke();
            return Task.FromResult<AutoTypeAppPolicy?>(null);
        }
        var canonical = NormalizeAppKey(app);
        AutoTypeAppPolicy? result = null;
        _settings.Update(s =>
        {
            string? key = s.AutoType.PerAppPolicies.Keys.FirstOrDefault(k => AppEquals(k, canonical));
            key ??= canonical;
            if (!s.AutoType.PerAppPolicies.TryGetValue(key, out var policy))
                s.AutoType.PerAppPolicies[key] = policy = new AutoTypeAppPolicy { App = canonical, Mode = GlobalMode, Wpm = s.AutoType.Wpm, TypoRate = s.AutoType.TypoRate };
            var resolved = mode is not null && AutoTypeModes.IsValid(mode) ? AutoTypeModes.Normalize(mode) : null;
            if (resolved is not null) { policy.Mode = resolved; policy.SendAfterType = sendAfterType ?? resolved == AutoTypeModes.AutoSend; }
            else if (sendAfterType.HasValue) policy.SendAfterType = sendAfterType.Value;
            if (allowCodeAutoType.HasValue) policy.AllowCodeAutoType = allowCodeAutoType.Value;
            // An explicit per-app auto-send opt-in is the acknowledgement; the first send still requires confirmation.
            if (unattendedAcknowledged.HasValue) policy.UnattendedAcknowledged = unattendedAcknowledged.Value;
            else if (resolved == AutoTypeModes.AutoSend && sendAfterType == true) policy.UnattendedAcknowledged = true;
            policy.App = canonical; result = policy;
        });
        StateChanged?.Invoke();
        return Task.FromResult(result);
    }

    public Task ModifyListAsync(string list, string app, bool add, CancellationToken ct = default)
    {
        var canonical = NormalizeAppKey(app);
        if (canonical.Length == 0) return Task.CompletedTask;
        _settings.Update(s =>
        {
            var target = list.Equals("allowlist", StringComparison.OrdinalIgnoreCase) ? s.AutoType.Allowlist : s.AutoType.Denylist;
            target.RemoveAll(x => AppEquals(x, canonical));
            if (add) target.Add(canonical);
            if (!add && list.StartsWith("deny", StringComparison.OrdinalIgnoreCase))
                foreach (var kv in s.AutoType.PerAppPolicies) if (AppEquals(kv.Key, canonical)) kv.Value.Mode = AutoTypeModes.Off;
        });
        StateChanged?.Invoke();
        return Task.CompletedTask;
    }

    public int Panic()
    {
        _watchEnabled = false;
        lock (_gate) { _watchTimer?.Dispose(); _watchTimer = null; }
        var count = 0;
        lock (_gate) foreach (var p in _prepared.Values.Where(p => !p.Executed && !p.Cancelled && !p.Blocked)) { p.Cancelled = true; count++; }
        _settings.Update(s => { s.AutoType.Panic = true; s.AutoType.GlobalMode = AutoTypeModes.Off; });
        _ = LogAsync(null, "panic", $"Panic engaged; {count} pending confirmation(s) cleared; global mode OFF.", decision: "panic");
        ModeChanged?.Invoke(AutoTypeModes.Off); StateChanged?.Invoke();
        return count;
    }
    public void ClearPanic() { _settings.Update(s => s.AutoType.Panic = false); StateChanged?.Invoke(); }
    public void StartWatch(bool enabled, int? cadenceMs = null, IEnumerable<string>? allowlist = null)
    {
        lock (_gate)
        {
            _watchEnabled = enabled;
            _watchAllowlist = allowlist?.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
            if (cadenceMs is > 0) _settings.Update(s => s.AutoType.CadenceMs = Math.Clamp(cadenceMs.Value, 300, 5000));
            _settings.Update(s => s.AutoType.SurfaceWatchEnabled = enabled);
            _watchTimer?.Dispose(); _watchTimer = null;
            if (enabled) _watchTimer = new Timer(_ => _ = WatchTickAsync(), null, 500, Math.Max(300, _settings.Current.AutoType.CadenceMs));
        }
        StateChanged?.Invoke();
    }
    public void StopWatch() => StartWatch(false);

    public async Task<PreparedAnswer> PrepareAsync(string? surfaceId = null, string? questionText = null, string? extraContext = null, string? variation = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var surface = _detector.GetSurface(surfaceId);
        if (surface is null) { await _detector.ScanAsync(true, 0.3, null, ct).ConfigureAwait(false); surface = _detector.GetSurface(surfaceId); }
        var question = (questionText ?? string.Empty).Trim();
        if (surface is null) return await BlockPreparedAsync("No editable surface was detected. Open the chat, composer or terminal and try again.", null, question, null, ct).ConfigureAwait(false);
        var policy = ResolvePolicy(surface);
        if (policy.HardBlocked) return await BlockPreparedAsync(policy.Reason, surface, question, policy, ct).ConfigureAwait(false);
        if (policy.EffectiveMode == AutoTypeModes.Off) return await BlockPreparedAsync(policy.Reason, surface, question, policy, ct).ConfigureAwait(false);
        if (question.Length == 0) question = (surface.PendingQuestion ?? string.Empty).Trim();
        if (question.Length == 0 && !surface.IsTerminal) return await BlockPreparedAsync("No question or request was detected on this surface. Include the text to answer.", surface, "", policy, ct).ConfigureAwait(false);
        var language = EffectiveLanguage(question);
        var maxWords = EffectiveMaxWords(surface, question);
        string text; AnswerPlan plan; QuestionClassification classification; bool needsProfile = false;
        if (surface.IsTerminal)
        {
            text = question.Trim(); plan = new AnswerPlan { Style = "terminal-command", QuestionType = QuestionTypes.General, ExpectedFormat = ExpectedFormats.OneLiner, LengthWords = Math.Max(1, TextUtils.WordCount(text)), Tone = "exact", StrategyHardCoded = true };
            classification = new QuestionClassification { IsQuestion = false, AddressedToUser = true, QuestionType = QuestionTypes.General, ExpectedFormat = ExpectedFormats.OneLiner, Confidence = 1, Rationale = "Terminal command" };
        }
        else
        {
            var context = string.Join("\n", new[] { surface.ConversationContext, extraContext }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var answer = await _answers.AnswerAsync(new AnswerRequest { QuestionText = question, MaxWords = maxWords, Language = language, Variation = variation, SurfaceType = surface.SurfaceType, SessionId = "autotype", ConversationContext = TextUtils.TruncateChars(context, 2600), ExtraContext = $"App: {surface.App}; surface: {surface.SurfaceType}; field: {FieldLabel(surface)}; recipient: {surface.Recipient}; subject: {surface.Subject}. Mirror the thread's length, language and tone." }, ct).ConfigureAwait(false);
            text = answer.Record.Text.Trim(); plan = answer.Record.Plan; classification = answer.Record.Classification; needsProfile = answer.NeedsProfileData;
        }
        if (surface.IsCodeEditor) text = StripCodeFences(text);
        if (string.IsNullOrWhiteSpace(text)) return await BlockPreparedAsync("The answer engine returned no answer; nothing to type.", surface, question, policy, ct).ConfigureAwait(false);
        var duplicate = _detector.CheckDuplicate(surface);
        if (duplicate is not null) return await BlockPreparedAsync(duplicate, surface, question, policy, ct, text, plan, classification).ConfigureAwait(false);
        var p = new PreparedAnswer
        {
            SurfaceId = surface.SurfaceId, App = surface.App, SurfaceType = surface.SurfaceType, QuestionText = question, AnswerText = text,
            Strategy = plan.Style, Plan = plan, Classification = classification, TargetFieldLabel = FieldLabel(surface), TargetFieldId = surface.FieldId,
            LengthWords = TextUtils.WordCount(text), Preview = TextUtils.TruncateChars(TextUtils.NormalizeWhitespace(text), 180), ExistingContent = NormalizeExisting(_settings.Current.AutoType.ExistingContent),
            Subject = surface.Subject, PendingTypingMode = _settings.Current.AutoType.TapToType ? "tap" : "human", Wpm = policy.Policy.Wpm > 0 ? policy.Policy.Wpm : _settings.Current.AutoType.Wpm,
            TypoRate = policy.Policy.TypoRate >= 0 ? policy.Policy.TypoRate : _settings.Current.AutoType.TypoRate, PolicyMode = policy.EffectiveMode,
            SurfaceConfidence = surface.Confidence, LowConfidenceSurface = surface.Confidence < 0.5, Variation = variation ?? string.Empty,
            ConversationContextUsed = TextUtils.TruncateChars(surface.ConversationContext ?? "", 2800), NeedsProfileImport = needsProfile,
            AnswerSignature = Hashing.ShortHash(TextUtils.NormalizeWhitespace(text).ToLowerInvariant())
        };
        var reasons = new List<string>();
        string sendMode = "draft";
        if (policy.EffectiveMode == AutoTypeModes.Suggest) { sendMode = "send_blocked"; reasons.Add("Suggest-only mode: answer shown, not typed."); }
        else
        {
            if (policy.EffectiveMode == AutoTypeModes.Confirm) reasons.Add("Confirmation mode: approve before typing.");
            if (surface.IsTerminal) sendMode = "send_blocked";
            else if (policy.SendAllowed) sendMode = "send_requires_confirm";
            else if (policy.EffectiveMode == AutoTypeModes.AutoSend) sendMode = "send_blocked";
            var current = (surface.CurrentValue ?? "").Trim();
            var normalizedAnswer = TextUtils.NormalizeWhitespace(text);
            if (normalizedAnswer.Length >= 16 && TextUtils.NormalizeWhitespace(current).Contains(normalizedAnswer, StringComparison.OrdinalIgnoreCase))
                return await BlockPreparedAsync("This field already contains the answer (duplicate guard).", surface, question, policy, ct, text, plan, classification).ConfigureAwait(false);
            if (current.Length > 0 && p.ExistingContent == "replace") reasons.Add("Field already contains text and the existing-content policy is 'replace'.");
            var pii = DetectPii(text);
            if (pii.Count > 0) { p.ContainsSensitiveData = true; reasons.Add($"Answer contains personal data ({string.Join(", ", pii)}) — extra confirmation required."); }
            if (p.LowConfidenceSurface) reasons.Add("Low-confidence surface (OCR fallback or weak field match) — confirm the target field.");
            if (sendMode == "send_requires_confirm")
            {
                if (policy.RequiresFirstSendConfirm) reasons.Add("First auto-send in this app requires explicit confirmation.");
                if (!(policy.Policy.UnattendedAcknowledged || _settings.Current.AutoType.UnattendedAcknowledgedApps.Any(a => MatchesApp(a, surface)))) reasons.Add("Auto-send is not acknowledged for unattended use in this app — confirm each send.");
            }
            if (sendMode == "send_blocked" && policy.EffectiveMode == AutoTypeModes.AutoSend) reasons.Add(policy.Reason);
        }
        p.ConfirmReasons = reasons;
        p.NeedsConfirm = policy.EffectiveMode != AutoTypeModes.Suggest && reasons.Count > 0;
        p.SendMode = sendMode;
        lock (_gate) { _prepared[p.UndoToken] = p; TrimPrepared(); }
        if (policy.EffectiveMode != AutoTypeModes.Suggest) await _detector.MarkDetectedAsync(surface, ct).ConfigureAwait(false);
        await LogAsync(p, "prepare", $"Prepared {p.LengthWords} words ({p.Strategy}), language={language}." + (reasons.Count > 0 ? " Reasons: " + string.Join(" ", reasons) : string.Empty), ct: ct).ConfigureAwait(false);
        try { Prepared?.Invoke(new AutoTypePreparedEvent { Prepared = p, Strip = BuildStrip(p) }); } catch { }
        StateChanged?.Invoke();
        return p;
    }

    private async Task<PreparedAnswer> BlockPreparedAsync(string reason, QuestionSurface? surface, string question, AutoTypePolicyResolution? policy, CancellationToken ct,
        string? text = null, AnswerPlan? plan = null, QuestionClassification? classification = null)
    {
        var p = new PreparedAnswer
        {
            SurfaceId = surface?.SurfaceId ?? "", App = surface?.App ?? "Unknown", SurfaceType = surface?.SurfaceType ?? SurfaceTypes.Unknown,
            QuestionText = question, AnswerText = text ?? "", TargetFieldLabel = surface is null ? "Field" : FieldLabel(surface), TargetFieldId = surface?.FieldId ?? "",
            PolicyMode = policy?.HardBlocked == true ? AutoTypeModes.Off : policy?.EffectiveMode ?? AutoTypeModes.Off, SendMode = "send_blocked",
            Blocked = true, BlockedReason = reason, Preview = string.IsNullOrWhiteSpace(text) ? "(blocked)" : TextUtils.TruncateChars(text!, 180),
            Plan = plan ?? new AnswerPlan(), Classification = classification ?? new QuestionClassification(), SurfaceConfidence = surface?.Confidence ?? 0,
            LowConfidenceSurface = surface is not null && surface.Confidence < 0.5
        };
        lock (_gate) { _prepared[p.UndoToken] = p; TrimPrepared(); }
        await LogAsync(p, "block", reason, decision: "blocked", ct: ct).ConfigureAwait(false);
        try { Blocked?.Invoke(reason); } catch { }
        try { Prepared?.Invoke(new AutoTypePreparedEvent { Prepared = p, Strip = BuildStrip(p) }); } catch { }
        StateChanged?.Invoke();
        return p;
    }

    public async Task<PreparedAnswer?> ConfirmAsync(string? undoToken = null, string method = "click", CancellationToken ct = default)
    {
        var p = GetPrepared(undoToken);
        if (p is null || p.Blocked || p.Cancelled) return p;
        p.Confirmed = true; p.ConfirmedAtUtc = DateTime.UtcNow;
        await LogAsync(p, "confirm", "Confirmed via " + method, decision: method, ct: ct).ConfigureAwait(false);
        StateChanged?.Invoke();
        return p;
    }

    public async Task<AutoTypeExecutionResult> ExecuteAsync(string? undoToken = null, AutoTypeTypingOptions? typing = null, string? existingContent = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var p = GetPrepared(undoToken);
        if (p is null) return new AutoTypeExecutionResult { Message = "No prepared answer. Prepare first." };
        if (p.Blocked) return new AutoTypeExecutionResult { Message = "Blocked: " + p.BlockedReason, Prepared = p };
        if (p.Cancelled || p.Sent) return new AutoTypeExecutionResult { Message = "This answer is cancelled or already sent.", Prepared = p };
        if (p.PolicyMode is AutoTypeModes.Off or AutoTypeModes.Suggest) return new AutoTypeExecutionResult { Message = $"Policy is {AutoTypeModes.Label(p.PolicyMode)} — no typing permitted.", Prepared = p };
        if (!p.Confirmed)
        {
            if (p.NeedsConfirm) return new AutoTypeExecutionResult { Message = "Confirmation required before typing: " + string.Join(" ", p.ConfirmReasons), Prepared = p };
            await ConfirmAsync(undoToken, "auto", ct).ConfigureAwait(false);
        }
        var settings = _settings.Current;
        try { _safety.CheckAutoTypeRate(settings.AutoType.PerMinute, settings.AutoType.PerHour); }
        catch (SafetyGateException ex) { await LogAsync(p, "block", ex.Message, ct: ct).ConfigureAwait(false); return new AutoTypeExecutionResult { Message = ex.Message, Prepared = p }; }
        var surface = await ResolveSurfaceAsync(p, true, ct).ConfigureAwait(false);
        if (surface is null) return new AutoTypeExecutionResult { Message = "Target field is no longer available; nothing was typed.", Prepared = p };
        var hard = AutoTypeBlocklist.MatchField(string.Join(" ", (surface.Labels ?? new List<string>()).Append(surface.Placeholder).Append(surface.CurrentValue))) ?? AutoTypeBlocklist.MatchProcess(surface.ProcessName, surface.WindowTitle) ?? AutoTypeBlocklist.MatchSurface((surface.App ?? "") + " " + surface.WindowTitle);
        if (surface.IsPassword || surface.IsHardBlocked || hard is not null)
        {
            var reason = hard ?? surface.HardBlockReason ?? "hard block: protected field";
            await LogAsync(p, "block", reason, ct: ct).ConfigureAwait(false);
            return new AutoTypeExecutionResult { Message = "Blocked at executor: " + reason, Prepared = p };
        }
        var policy = ResolvePolicy(surface);
        if (policy.HardBlocked || !policy.AllowedToType) return new AutoTypeExecutionResult { Message = policy.Reason, Prepared = p };
        var options = new AutoTypeTypingOptions { Mode = EffectiveTypingMode(p, typing), Wpm = Math.Clamp(typing?.Wpm ?? p.Wpm, 20, 200), TypoRate = Math.Clamp(typing?.TypoRate ?? p.TypoRate, 0, 0.1), PauseAfterEnter = typing?.PauseAfterEnter ?? true };
        var snapshot = new AutoTypeSnapshot { UndoToken = p.UndoToken, SurfaceId = surface.SurfaceId, App = p.App, FieldId = surface.FieldId, FieldLabel = p.TargetFieldLabel, PreTypeValue = surface.CurrentValue ?? "", TypedValue = p.AnswerText, AnswerSignature = p.AnswerSignature };
        try { await _store.SaveAsync(SnapshotKind, snapshot.Id, snapshot, ct).ConfigureAwait(false); }
        catch (Exception ex) { return new AutoTypeExecutionResult { Message = "Snapshot could not be saved; aborting auto-type: " + ex.Message, Prepared = p }; }
        lock (_gate) _snapshots[p.UndoToken] = snapshot;
        var existing = NormalizeExisting(existingContent ?? p.ExistingContent);
        var hasText = !string.IsNullOrWhiteSpace(surface.CurrentValue);
        try
        {
            await _input.ClickAsync(surface.Bounds.CenterX, surface.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
            await Task.Delay(80, ct).ConfigureAwait(false);
            if (hasText && existing == "replace") await _input.ReplaceFieldAsync(p.AnswerText, options, ct).ConfigureAwait(false);
            else
            {
                if (hasText) { await _input.PressKeyAsync("CTRL+END", ct).ConfigureAwait(false); await Task.Delay(40, ct).ConfigureAwait(false); }
                await _input.TypeAsync((hasText ? (surface.IsMultiline ? "\n" : " ") : "") + p.AnswerText, options, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { await LogAsync(p, "cancel", "Typing aborted by kill switch/cancellation.").ConfigureAwait(false); throw; }
        catch (Exception ex) { await LogAsync(p, "block", "Typing failed: " + ex.Message, ct: ct).ConfigureAwait(false); return new AutoTypeExecutionResult { Message = "Typing failed: " + ex.Message, Prepared = p }; }
        p.Executed = true; p.ExecutedAtUtc = DateTime.UtcNow; p.PendingTypingMode = options.Mode; p.ExistingContent = existing;
        _safety.RecordAutoType();
        try { await _detector.MarkTypedAsync(surface, surface.QuestionSignature, p.AnswerSignature, p.AnswerText, p.QuestionText, ct).ConfigureAwait(false); } catch { }
        await LogAsync(p, "execute", $"Typed {p.AnswerText.Length} chars in {options.Mode} mode (snapshot {snapshot.Id[..8]}).", sent: false, undoAvailable: true, snapshotId: snapshot.Id, ct: ct).ConfigureAwait(false);
        Executed?.Invoke(p); StateChanged?.Invoke();
        return new AutoTypeExecutionResult { Success = true, Message = $"Typed {p.LengthWords} words into {p.App} ({options.Mode} mode).", Prepared = p };
    }

    public async Task<AutoTypeSendResult> SendAsync(string? undoToken = null, bool confirm = false, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var p = GetPrepared(undoToken);
        if (p is null) return new AutoTypeSendResult { Message = "No prepared answer." };
        if (p.Blocked || p.Cancelled) return new AutoTypeSendResult { Message = "Answer is blocked or cancelled.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        if (!p.Confirmed || !p.Executed || p.Sent) return new AutoTypeSendResult { Message = "Confirm and type the answer before sending.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        if (p.SurfaceType == SurfaceTypes.Terminal) return new AutoTypeSendResult { Message = "Terminal surfaces are never auto-sent. Press Enter yourself.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        if (p.SendMode != "send_requires_confirm") return new AutoTypeSendResult { Message = "Sending is blocked for this surface (policy or missing send control).", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        if (!confirm) return new AutoTypeSendResult { Message = "Sending requires explicit confirmation.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        var surface = await ResolveSurfaceAsync(p, true, ct).ConfigureAwait(false);
        if (surface is null) return new AutoTypeSendResult { Message = "Send control could not be verified (surface missing); nothing was sent.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        var policy = ResolvePolicy(surface);
        if (policy.HardBlocked || !policy.SendAllowed) return new AutoTypeSendResult { Message = "Send blocked: " + policy.Reason, UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        if (!surface.HasSendControl || surface.SendControlBounds is not { IsEmpty: false } bounds)
            return new AutoTypeSendResult { Message = "Send control could not be verified — draft remains in the field; press send manually.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        if (string.IsNullOrWhiteSpace(surface.SendControlLabel) || !Regex.IsMatch(surface.SendControlLabel, @"^(send|post|reply|submit|comment|send reply)", RegexOptions.IgnoreCase))
            return new AutoTypeSendResult { Message = "Detected control is not a verified send button; nothing was sent.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        try { _safety.CheckAutoSendRate(_settings.Current.AutoType.AutoSendsPerHour); }
        catch (SafetyGateException ex) { return new AutoTypeSendResult { Message = ex.Message, UndoToken = p.UndoToken, SurfaceId = p.SurfaceId }; }
        await _input.ClickAsync(bounds.CenterX, bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
        await Task.Delay(500, ct).ConfigureAwait(false);
        var after = await _detector.ScanAsync(true, 0.25, null, ct).ConfigureAwait(false);
        var same = after.Surfaces.FirstOrDefault(x => x.SurfaceId == p.SurfaceId || (x.App == p.App && x.FieldId == p.TargetFieldId));
        var snippet = TextUtils.TruncateChars(p.AnswerText.Trim(), 24);
        var verified = same is null || string.IsNullOrWhiteSpace(same.CurrentValue) || !same.CurrentValue.Contains(snippet, StringComparison.OrdinalIgnoreCase);
        if (!verified) return new AutoTypeSendResult { Message = $"Clicked '{surface.SendControlLabel}' but the draft still appears — not verified as sent.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
        p.Sent = true; _safety.RecordAutoSend();
        _settings.Update(s => { foreach (var kv in s.AutoType.PerAppPolicies) if (MatchesApp(kv.Key, surface)) kv.Value.FirstSendConfirmed = true; });
        await LogAsync(p, "send", $"Sent via '{surface.SendControlLabel}' and verified.", sent: true, undoAvailable: _snapshots.ContainsKey(p.UndoToken), ct: ct).ConfigureAwait(false);
        Sent?.Invoke(p); StateChanged?.Invoke();
        return new AutoTypeSendResult { Success = true, Message = $"Sent via '{surface.SendControlLabel}' and verified.", UndoToken = p.UndoToken, SurfaceId = p.SurfaceId };
    }

    public async Task<AutoTypeUndoResult> UndoAsync(string? undoToken = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        AutoTypeSnapshot? snapshot;
        lock (_gate)
        {
            snapshot = !IsLatest(undoToken) && undoToken is not null && _snapshots.TryGetValue(undoToken, out var exact) && !exact.Restored ? exact : _snapshots.Values.Where(s => !s.Restored).OrderByDescending(s => s.CreatedAtUtc).FirstOrDefault();
        }
        if (snapshot is null) return new AutoTypeUndoResult { Message = "Nothing to undo (no snapshot found)." };
        var surface = await ResolveSurfaceAsync(snapshot, true, ct).ConfigureAwait(false);
        if (surface is null) return new AutoTypeUndoResult { Message = "The field to restore could not be located; open the same window and retry.", UndoToken = snapshot.UndoToken, SurfaceId = snapshot.SurfaceId, RestoredValue = snapshot.PreTypeValue };
        try
        {
            await _input.ClickAsync(surface.Bounds.CenterX, surface.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
            await Task.Delay(80, ct).ConfigureAwait(false);
            await _input.ReplaceFieldAsync(snapshot.PreTypeValue, new AutoTypeTypingOptions { Mode = "instant" }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) { return new AutoTypeUndoResult { Success = false, Message = "Undo typing failed: " + ex.Message, UndoToken = snapshot.UndoToken, SurfaceId = snapshot.SurfaceId }; }
        snapshot.Restored = true; snapshot.RestoredAtUtc = DateTime.UtcNow;
        try { await _store.SaveAsync(SnapshotKind, snapshot.Id, snapshot, ct).ConfigureAwait(false); } catch { }
        lock (_gate) if (_prepared.TryGetValue(snapshot.UndoToken, out var p)) p.Cancelled = true;
        try { await _detector.ResetAnswerStateAsync(snapshot.SurfaceId, ct).ConfigureAwait(false); } catch { }
        var result = new AutoTypeUndoResult { Success = true, Message = "Restored the field to its previous content.", UndoToken = snapshot.UndoToken, SurfaceId = snapshot.SurfaceId, RestoredValue = snapshot.PreTypeValue };
        await LogAsync(GetPrepared(snapshot.UndoToken), "undo", result.Message, decision: "undo", snapshotId: snapshot.Id, ct: ct).ConfigureAwait(false);
        Undone?.Invoke(result); StateChanged?.Invoke();
        return result;
    }

    public async Task<PreparedAnswer> RetryAsync(string? undoToken = null, string? variation = "shorter", CancellationToken ct = default)
    {
        var original = GetPrepared(undoToken);
        if (original is null) return await BlockPreparedAsync("No previous auto-type to retry.", null, "", null, ct).ConfigureAwait(false);
        bool hasSnapshot;
        lock (_gate) hasSnapshot = _snapshots.TryGetValue(original.UndoToken, out var s) && !s.Restored;
        var undo = hasSnapshot ? await UndoAsync(original.UndoToken, ct).ConfigureAwait(false) : null;
        var p = await PrepareAsync(original.SurfaceId, original.QuestionText, null, variation, ct).ConfigureAwait(false);
        p.ParentUndoToken = original.UndoToken;
        if (undo is not null && !undo.Success) { p.Blocked = true; p.BlockedReason = "Retry could not restore previous text: " + undo.Message; }
        await LogAsync(p, "retry", "Regenerated with variation '" + variation + "'.", decision: variation ?? "", ct: ct).ConfigureAwait(false);
        StateChanged?.Invoke();
        return p;
    }

    public async Task<PreparedAnswer?> CancelAsync(string? undoToken = null, CancellationToken ct = default)
    {
        var p = GetPrepared(undoToken);
        if (p is null) return null;
        p.Cancelled = true;
        await LogAsync(p, "cancel", "Cancelled by user.", decision: "cancel", ct: ct).ConfigureAwait(false);
        StateChanged?.Invoke();
        return p;
    }

    public async Task<AutoTypeUndoResult> RevertLogAsync(string? entryOrToken = null, CancellationToken ct = default)
    {
        AutoTypeLogEntry? entry;
        lock (_gate)
        {
            entry = IsLatest(entryOrToken) ? _log.Where(e => e.EventKind == "execute" && e.UndoAvailable).OrderByDescending(e => e.AtUtc).FirstOrDefault() : _log.FirstOrDefault(e => e.Id == entryOrToken || e.UndoToken == entryOrToken);
        }
        if (entry is null) return new AutoTypeUndoResult { Message = "No auto-type log entry with an undo available was found." };
        var result = await UndoAsync(entry.UndoToken, ct).ConfigureAwait(false);
        await LogAsync(null, "revert", "Reverted log entry: " + result.Message, decision: "revert", ct: ct).ConfigureAwait(false);
        return result;
    }

    public async Task<IReadOnlyList<AutoTypeLogEntry>> GetLogAsync(AutoTypeLogFilter? filter = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        filter ??= new AutoTypeLogFilter();
        IEnumerable<AutoTypeLogEntry> q; lock (_gate) q = _log.ToList();
        if (!string.IsNullOrWhiteSpace(filter.App)) q = q.Where(e => e.App.Contains(filter.App!, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(filter.Mode)) q = q.Where(e => string.Equals(e.Mode, AutoTypeModes.Normalize(filter.Mode), StringComparison.OrdinalIgnoreCase));
        if (filter.Sent.HasValue) q = q.Where(e => e.Sent == filter.Sent.Value);
        if (!string.IsNullOrWhiteSpace(filter.EventKind)) q = q.Where(e => string.Equals(e.EventKind, filter.EventKind, StringComparison.OrdinalIgnoreCase));
        var since = filter.SinceUtc;
        if (since is null && !string.IsNullOrWhiteSpace(filter.Since))
        {
            var raw = filter.Since!.Trim().ToLowerInvariant();
            if (raw == "today") since = DateTime.Today.ToUniversalTime();
            else if (raw.StartsWith("last", StringComparison.Ordinal)) { var m = Regex.Match(raw, @"\d+"); since = DateTime.UtcNow.AddHours(-(m.Success ? int.Parse(m.Value) : 24)); }
            else if (DateTime.TryParse(raw, out var d)) since = d.Kind == DateTimeKind.Utc ? d : d.ToUniversalTime();
        }
        if (since.HasValue) q = q.Where(e => e.AtUtc >= since.Value);
        return q.OrderByDescending(e => e.AtUtc).Take(Math.Clamp(filter.Limit <= 0 ? 200 : filter.Limit, 1, 1000)).ToList();
    }

    public AutoTypeConfirmationStrip BuildStrip(PreparedAnswer p)
    {
        var countdown = !p.Blocked && !p.NeedsConfirm && p.PolicyMode is AutoTypeModes.AutoDraft or AutoTypeModes.AutoSend ? _settings.Current.AutoType.ConfirmCountdownSeconds : 0;
        return new AutoTypeConfirmationStrip
        {
            UndoToken = p.UndoToken, App = p.App, SurfaceType = p.SurfaceType,
            FieldLabel = string.IsNullOrWhiteSpace(p.TargetFieldLabel) ? "Input field" : p.TargetFieldLabel,
            AnswerPreview = string.IsNullOrWhiteSpace(p.Preview) ? TextUtils.TruncateChars(p.AnswerText, 180) : p.Preview,
            CountdownSeconds = countdown, ShowType = true, ShowEdit = true, ShowSkip = true,
            ShowSend = p.SendMode == "send_requires_confirm" && !p.Blocked, ShowNeverForApp = true,
            Headline = p.Blocked ? "Auto-type blocked" : p.PolicyMode == AutoTypeModes.Suggest ? "Suggestion only" : p.NeedsConfirm ? "Confirm before typing" : p.PolicyMode == AutoTypeModes.AutoSend ? "Auto-send ready" : "Auto-draft ready",
            SendModeLabel = p.SendMode switch { "send_requires_confirm" => "Send after your confirmation", "send_blocked" => "Sending blocked", _ => "Draft only — will not send" }
        };
    }

    public static List<string> DetectPii(string? text)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        if (PiiEmail.IsMatch(text)) list.Add("email");
        if (PiiPhone.IsMatch(text)) list.Add("phone");
        if (PiiSsn.IsMatch(text)) list.Add("SSN");
        if (PiiCard.IsMatch(text)) list.Add("card-like number");
        if (PiiIban.IsMatch(text)) list.Add("bank account");
        return list;
    }

    private async Task<AutoTypeLogEntry> LogAsync(PreparedAnswer? p, string kind, string detail, string decision = "", bool? sent = null, bool undoAvailable = false, string snapshotId = "", CancellationToken ct = default)
    {
        var entry = new AutoTypeLogEntry
        {
            UndoToken = p?.UndoToken ?? "", EventKind = kind, SurfaceId = p?.SurfaceId ?? "", App = p?.App ?? "", SurfaceType = p?.SurfaceType ?? "",
            FieldLabel = p?.TargetFieldLabel ?? "", AnswerSignature = p?.AnswerSignature ?? "", AnswerLength = p?.AnswerText.Length ?? 0,
            Mode = p?.PolicyMode ?? GlobalMode, Sent = sent ?? p?.Sent ?? false, UserDecision = decision, Detail = detail, UndoAvailable = undoAvailable, SnapshotId = snapshotId
        };
        lock (_gate) { _log.Add(entry); if (_log.Count > 3000) _log.RemoveRange(0, _log.Count - 1500); }
        try { await _store.SaveAsync(LogKind, entry.Id, entry, ct).ConfigureAwait(false); } catch (Exception ex) { _logger.Log("DEBUG", "Auto-type log persist failed: " + ex.Message); }
        try { LogAdded?.Invoke(entry); } catch { }
        return entry;
    }

    private async Task WatchTickAsync()
    {
        if (!_watchEnabled || _settings.Current.AutoType.Panic || GlobalMode == AutoTypeModes.Off) return;
        if (Interlocked.Exchange(ref _watchBusy, 1) == 1) return;
        try
        {
            List<string>? allow; lock (_gate) allow = _watchAllowlist?.ToList();
            var scan = await _detector.ScanAsync(true, 0.5, allow).ConfigureAwait(false);
            var surface = scan.Surfaces.FirstOrDefault(x => !x.IsHardBlocked && !x.IsPassword && x.Confidence >= 0.5 && x.PendingQuestion.Trim().Length >= 6 && x.SurfaceType != SurfaceTypes.SearchBox);
            if (surface is null) return;
            var key = surface.SurfaceId + "|" + surface.QuestionSignature;
            lock (_gate) { if (key == _lastWatchSignature && (DateTime.UtcNow - _lastWatchAtUtc).TotalMilliseconds < Math.Max(1500, _settings.Current.AutoType.DebounceMs + 1200)) return; _lastWatchSignature = key; _lastWatchAtUtc = DateTime.UtcNow; }
            if (_detector.CheckDuplicate(surface) is not null) return;
            var p = await PrepareAsync(surface.SurfaceId).ConfigureAwait(false);
            if (p.Blocked || p.PolicyMode is not (AutoTypeModes.AutoDraft or AutoTypeModes.AutoSend) || p.NeedsConfirm) return;
            await ConfirmAsync(p.UndoToken, "auto-countdown").ConfigureAwait(false);
            var execution = await ExecuteAsync(p.UndoToken).ConfigureAwait(false);
            if (execution.Success && p.PolicyMode == AutoTypeModes.AutoSend && p.SendMode == "send_requires_confirm") await SendAsync(p.UndoToken, true).ConfigureAwait(false);
        }
        catch (Exception ex) { _logger.Log("DEBUG", "Surface watch tick failed: " + ex.Message); }
        finally { Interlocked.Exchange(ref _watchBusy, 0); }
    }

    private async Task<QuestionSurface?> ResolveSurfaceAsync(PreparedAnswer p, bool rescan, CancellationToken ct)
    {
        var surface = _detector.GetSurface(p.SurfaceId);
        if (surface is not null) return surface;
        if (!rescan) return null;
        await _detector.ScanAsync(true, 0.25, null, ct).ConfigureAwait(false);
        return _detector.GetSurface(p.SurfaceId) ?? _detector.ListSurfaces().FirstOrDefault(x => x.App == p.App && x.FieldId == p.TargetFieldId && x.SurfaceType == p.SurfaceType);
    }
    private async Task<QuestionSurface?> ResolveSurfaceAsync(AutoTypeSnapshot snapshot, bool rescan, CancellationToken ct)
    {
        var surface = _detector.GetSurface(snapshot.SurfaceId);
        if (surface is not null) return surface;
        if (!rescan) return null;
        await _detector.ScanAsync(true, 0.25, null, ct).ConfigureAwait(false);
        return _detector.GetSurface(snapshot.SurfaceId) ?? _detector.ListSurfaces().FirstOrDefault(x => x.App == snapshot.App && x.FieldId == snapshot.FieldId);
    }
    private string EffectiveTypingMode(PreparedAnswer p, AutoTypeTypingOptions? typing)
    {
        var mode = (typing?.Mode ?? string.Empty).Trim().ToLowerInvariant();
        if (mode.Length == 0) mode = _settings.Current.AutoType.TapToType ? "tap" : p.PendingTypingMode;
        if (mode is not ("human" or "tap" or "instant")) mode = "human";
        if (_settings.Current.AutoType.TapToType && mode != "instant") mode = "tap";
        if (p.LowConfidenceSurface && mode == "human") { p.FallbackReason = "Degraded to tap-to-type on low-confidence surface."; mode = "tap"; }
        return mode;
    }
    private static string EffectiveLanguage(string question)
    {
        var hint = TextUtils.DetectLanguageHint(question);
        return hint == "en" ? "en" : hint;
    }
    private static int EffectiveMaxWords(QuestionSurface s, string question)
    {
        var max = s.SurfaceType switch { SurfaceTypes.ChatInput or SurfaceTypes.Dm => 60, SurfaceTypes.CommentBox => 45, SurfaceTypes.EmailCompose or SurfaceTypes.TicketReply => 180, SurfaceTypes.CodeEditor => 220, SurfaceTypes.Terminal => 40, _ => 100 };
        if (s.SurfaceType is SurfaceTypes.ChatInput or SurfaceTypes.Dm && TextUtils.WordCount(question) <= 8) max = 45;
        return max;
    }
    private static string NormalizeExisting(string? value) => (value ?? "append").Trim().ToLowerInvariant() == "replace" ? "replace" : "append";
    private static string FieldLabel(QuestionSurface s) => (s.Labels ?? new List<string>()).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) is { Length: > 0 } l ? TextUtils.TruncateChars(l, 40) : s.SurfaceType == SurfaceTypes.EmailCompose ? "Message body" : s.SurfaceType == SurfaceTypes.Terminal ? "Terminal" : "Input field";
    private static string StripCodeFences(string text) => string.Join("\n", text.Split('\n').Where(l => !Regex.IsMatch(l.Trim(), "^```"))).Trim();
    private void TrimPrepared()
    {
        var keep = _prepared.Values.OrderByDescending(p => p.CreatedAtUtc).Skip(40).Select(p => p.UndoToken).ToList();
        foreach (var key in keep) _prepared.Remove(key);
    }

    public void Dispose() { lock (_gate) { _watchTimer?.Dispose(); _watchTimer = null; } }
}

