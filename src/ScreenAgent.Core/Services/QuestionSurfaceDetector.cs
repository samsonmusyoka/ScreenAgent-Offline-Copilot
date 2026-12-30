using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Detects editable question surfaces (chat inputs, email composers, ticket replies, comments, DMs,
/// code editors, terminals, form fields) from the latest UIA+OCR screen snapshot. Applies the hard
/// blocklist at detection time, falls back to OCR when UIA exposes no editable field, and persists
/// per-surface state so the orchestrator can guard against duplicate answers.
/// </summary>
public sealed class QuestionSurfaceDetector
{
    private const string StateKind = "surface_state";
    private static readonly string[] TerminalProcesses = { "windowsterminal", "wt", "cmd", "powershell", "pwsh", "conhost", "mintty", "bash", "ubuntu", "wsl" };
    private static readonly string[] CodeProcesses = { "code", "devenv", "cursor", "rider64", "idea64", "pycharm64", "sublime_text", "notepad++", "zed" };
    private static readonly Regex TerminalTitle = new(@"\b(terminal|powershell|command prompt|cmd\.exe|wsl|ubuntu|bash)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CodeTitle = new(@"\b(visual studio code|vs code|cursor|visual studio|intellij|pycharm|rider|sublime|notepad\+\+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EmailTitle = new(@"\b(new message|compose|reply|reply all|forward|write|re:)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ChatPlaceholder = new(@"\b(message|type a message|write a message|send a message|reply|chat|ask|respond|type here|say something)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CommentPlaceholder = new(@"\b(add a comment|write a comment|comment|add a note|leave a reply)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SearchPlaceholder = new(@"\b(search|find|filter)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EmailFieldLabel = new(@"^(to|recipients?|cc|bcc|subject)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SendButtonName = new(@"^(send|send message|send email|send now|reply|reply all|post|post comment|submit|comment|reply to customer|send reply)(\s*\(.*\))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SubjectLine = new(@"\b(?:subject|re):\s*(.{2,120})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] MeetingApps = { "slack", "teams", "ms-teams", "discord", "whatsapp", "telegram", "signal", "messenger" };

    private enum SurfaceKind { Chat, Email, Ticket, Comment, Dm, Code, Terminal, Search, Form }

    private readonly SettingsService _settings;
    private readonly IScreenCaptureService _screen;
    private readonly IAppLogger _logger;
    private readonly DocumentStore _store;
    private readonly object _gate = new();
    private readonly Dictionary<string, QuestionSurface> _surfaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SurfaceStateRecord> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public SurfaceScanResult? LastScan { get; private set; }
    public event Action<SurfaceScanResult>? SurfacesScanned;

    public QuestionSurfaceDetector(SettingsService settings, IScreenCaptureService screen, DocumentStore store, IAppLogger logger)
    {
        _settings = settings;
        _screen = screen;
        _store = store;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            try
            {
                foreach (var record in await _store.ListAsync<SurfaceStateRecord>(StateKind, ct).ConfigureAwait(false))
                    _states[record.SurfaceId] = record;
            }
            catch (Exception ex) { _logger.Log("WARN", "Surface state could not be loaded", ex); }
            _initialized = true;
        }
        finally { _initGate.Release(); }
    }

    public async Task<SurfaceScanResult> ScanAsync(bool includeScreenOcr = true, double minConfidence = 0.5, IEnumerable<string>? apps = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var state = await _screen.GetStateAsync(true, ct).ConfigureAwait(false);
        var appFilter = apps?.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
        var result = ScanState(state, includeScreenOcr, minConfidence, appFilter);
        lock (_gate)
        {
            _surfaces.Clear();
            foreach (var surface in result.Surfaces)
            {
                // Apply persisted duplicate/answer state.
                if (_states.TryGetValue(surface.SurfaceId, out var record))
                {
                    if (record.LastTypedSignature.Length > 0) surface.LastTypedSignature = record.LastTypedSignature;
                    if (record.LastQuestionSignature.Length > 0 && record.LastQuestionSignature == surface.QuestionSignature && record.AlreadyAnswered)
                        surface.AlreadyAnswered = true;
                }
                _surfaces[surface.SurfaceId] = surface;
            }
            LastScan = result;
        }
        try { SurfacesScanned?.Invoke(result); } catch { }
        _logger.Log("INFO", $"Surface scan: {result.Surfaces.Count} surface(s){(result.UsedOcrFallback ? " (OCR fallback)" : string.Empty)} on {state.ProcessName}.");
        return result;
    }

    public IReadOnlyList<QuestionSurface> ListSurfaces()
    {
        lock (_gate) return _surfaces.Values.OrderByDescending(s => s.Confidence).ToList();
    }

    public QuestionSurface? GetSurface(string? idOrAlias)
    {
        lock (_gate)
        {
            if (_surfaces.Count == 0) return null;
            var alias = (idOrAlias ?? "latest").Trim();
            if (alias.StartsWith("latest:", StringComparison.OrdinalIgnoreCase))
            {
                var filter = alias["latest:".Length..].Trim();
                return _surfaces.Values.OrderByDescending(s => s.Confidence).FirstOrDefault(s =>
                    s.App.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
                    s.SurfaceType.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
                    s.ProcessName.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
                    s.App.Contains(filter, StringComparison.OrdinalIgnoreCase));
            }
            if (alias.Equals("latest", StringComparison.OrdinalIgnoreCase) || alias.Equals("last", StringComparison.OrdinalIgnoreCase))
                return _surfaces.Values.OrderByDescending(s => s.Confidence).FirstOrDefault();
            if (_surfaces.TryGetValue(alias, out var exact)) return exact;
            return _surfaces.Values.FirstOrDefault(s => s.SurfaceId == alias || s.FieldId == alias || s.App.Equals(alias, StringComparison.OrdinalIgnoreCase));
        }
    }

    public SurfaceStateRecord? GetState(string surfaceId)
    {
        lock (_gate) return _states.TryGetValue(surfaceId, out var record) ? record : null;
    }

    /// <summary>Returns a non-empty reason when this surface/question was already answered or typed.</summary>
    public string? CheckDuplicate(QuestionSurface surface)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(surface.SurfaceId, out var record)) return null;
            if (record.LastQuestionSignature == surface.QuestionSignature && record.AlreadyAnswered)
                return "This question was already answered on this surface.";
            if (record.LastTypedSignature.Length > 0 && record.LastTypedSignature == surface.QuestionSignature && record.AlreadyAnswered)
                return "This exact question was already typed.";
            return null;
        }
    }

    public async Task<SurfaceStateRecord> MarkTypedAsync(QuestionSurface surface, string questionSignature, string answerSignature, string answer, string question, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        SurfaceStateRecord record;
        lock (_gate)
        {
            if (!_states.TryGetValue(surface.SurfaceId, out record!)) _states[surface.SurfaceId] = record = new SurfaceStateRecord { SurfaceId = surface.SurfaceId };
            if (!string.IsNullOrWhiteSpace(question)) record.Turns.Add(new SurfaceTurn { Question = TextUtils.TruncateChars(question, 500), Answer = TextUtils.TruncateChars(answer, 2000) });
            if (record.Turns.Count > 20) record.Turns.RemoveRange(0, record.Turns.Count - 20);
            record.LastQuestionSignature = questionSignature;
            record.LastTypedSignature = questionSignature;
            record.LastTypedAnswer = TextUtils.TruncateChars(answer, 2000);
            record.AlreadyAnswered = true;
            record.LastDetectedUtc = DateTime.UtcNow;
            record.LastTypedUtc = DateTime.UtcNow;
        }
        await _store.SaveAsync(StateKind, surface.SurfaceId, record, ct).ConfigureAwait(false);
        return record;
    }

    /// <summary>Clears the answered/typed flags for a surface after an undo so a retry is not blocked by the duplicate guard.</summary>
    public async Task ResetAnswerStateAsync(string surfaceId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        SurfaceStateRecord? record;
        lock (_gate)
        {
            if (_states.TryGetValue(surfaceId, out record))
            {
                record.AlreadyAnswered = false;
                record.LastQuestionSignature = string.Empty;
                record.LastTypedSignature = string.Empty;
            }
            foreach (var s in _surfaces.Values.Where(s => s.SurfaceId == surfaceId))
            {
                s.AlreadyAnswered = false;
                s.LastTypedSignature = string.Empty;
            }
        }
        if (record is not null) await _store.SaveAsync(StateKind, surfaceId, record, ct).ConfigureAwait(false);
    }

    public async Task MarkDetectedAsync(QuestionSurface surface, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_states.TryGetValue(surface.SurfaceId, out var record)) _states[surface.SurfaceId] = record = new SurfaceStateRecord { SurfaceId = surface.SurfaceId };
            if (record.LastQuestionSignature != surface.QuestionSignature)
            {
                record.LastQuestionSignature = surface.QuestionSignature;
                record.AlreadyAnswered = false;
            }
            record.LastDetectedUtc = DateTime.UtcNow;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Clears detected surfaces (surfaceId "*" clears all). With resetState, persisted duplicate-guard state is removed too.</summary>
    public async Task<int> ClearAsync(string? surfaceId = "*", bool resetState = false, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var removed = 0;
        List<string> stateKeys;
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(surfaceId) || surfaceId == "*")
            {
                removed = _surfaces.Count;
                _surfaces.Clear();
                stateKeys = resetState ? _states.Keys.ToList() : new List<string>();
                if (resetState) _states.Clear();
            }
            else
            {
                if (_surfaces.Remove(surfaceId)) removed = 1;
                stateKeys = resetState && _states.Remove(surfaceId) ? new List<string> { surfaceId } : new List<string>();
            }
        }
        foreach (var key in stateKeys) await _store.DeleteAsync(StateKind, key, ct).ConfigureAwait(false);
        if (resetState) LastScan = null;
        return removed;
    }

    public async Task<int> ClearStateAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        List<string> keys;
        lock (_gate)
        {
            keys = _states.Keys.ToList();
            _states.Clear();
            foreach (var surface in _surfaces.Values) { surface.AlreadyAnswered = false; surface.LastTypedSignature = string.Empty; }
        }
        foreach (var key in keys) await _store.DeleteAsync(StateKind, key, ct).ConfigureAwait(false);
        return keys.Count;
    }

    public static string AppFromProcess(string? processName, string? windowTitle = "")
    {
        var p = (processName ?? string.Empty).ToLowerInvariant().Replace(".exe", string.Empty).Trim();
        var title = windowTitle ?? string.Empty;
        string? mapped = p switch
        {
            "chrome" or "google-chrome" => "Chrome",
            "msedge" => "Edge",
            "firefox" => "Firefox",
            "brave" => "Brave",
            "slack" => "Slack",
            "ms-teams" or "teams" => "Microsoft Teams",
            "discord" => "Discord",
            "telegram" => "Telegram",
            "whatsapp" => "WhatsApp",
            "whatsappbusiness" or "whatsapp.root" => "WhatsApp",
            "outlook" or "olk" => "Outlook",
            "code" => "VS Code",
            "cursor" => "Cursor",
            "devenv" => "Visual Studio",
            "windowsterminal" or "wt" => "Windows Terminal",
            "cmd" or "powershell" or "pwsh" or "conhost" => "Terminal",
            "notepad" => "Notepad",
            "notepad++" => "Notepad++",
            "winword" => "Word",
            "excel" => "Excel",
            "intercom" => "Intercom",
            "zendesk" => "Zendesk",
            "explorer" => "File Explorer",
            _ => null
        };
        if (mapped is not null) return mapped;
        // Web apps running inside a browser process: use the window title.
        if (p is "chrome" or "msedge" or "firefox" or "brave") return ShortTitle(title);
        return string.IsNullOrWhiteSpace(title) ? (p.Length > 0 ? char.ToUpperInvariant(p[0]) + p[1..] : "Unknown") : ShortTitle(title);
    }

    private static string ShortTitle(string title)
    {
        var t = TextUtils.NormalizeWhitespace(title);
        if (Regex.IsMatch(t, @"\b(gmail|inbox)\b", RegexOptions.IgnoreCase)) return "Gmail";
        if (Regex.IsMatch(t, @"\boutlook\b", RegexOptions.IgnoreCase)) return "Outlook";
        if (Regex.IsMatch(t, @"\bslack\b", RegexOptions.IgnoreCase)) return "Slack";
        if (Regex.IsMatch(t, @"\bwhatsapp\b", RegexOptions.IgnoreCase)) return "WhatsApp";
        if (Regex.IsMatch(t, @"\btelegram\b", RegexOptions.IgnoreCase)) return "Telegram";
        if (Regex.IsMatch(t, @"\bdiscord\b", RegexOptions.IgnoreCase)) return "Discord";
        if (Regex.IsMatch(t, @"\bintercom\b", RegexOptions.IgnoreCase)) return "Intercom";
        if (Regex.IsMatch(t, @"\bzendesk\b", RegexOptions.IgnoreCase)) return "Zendesk";
        if (Regex.IsMatch(t, @"\bgithub\b", RegexOptions.IgnoreCase)) return "GitHub";
        if (Regex.IsMatch(t, @"\blinkedin\b", RegexOptions.IgnoreCase)) return "LinkedIn";
        if (Regex.IsMatch(t, @"\bteams\b", RegexOptions.IgnoreCase)) return "Microsoft Teams";
        var first = t.Split(new[] { " - ", " | ", " — " }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? t;
        return TextUtils.TruncateChars(first, 28);
    }

    private static SurfaceKind ClassifyKind(string processLower, string windowTitle, string app, ElementInfo element, out bool isComment, out bool isCode)
    {
        isComment = false;
        isCode = false;
        var label = $"{element.Name} {element.Placeholder} {element.HelpText} {element.AutomationId}".ToLowerInvariant();
        var titleLower = windowTitle.ToLowerInvariant();
        if (TerminalProcesses.Contains(processLower) || TerminalTitle.IsMatch(windowTitle)) return SurfaceKind.Terminal;
        if (CodeProcesses.Contains(processLower) || CodeTitle.IsMatch(windowTitle))
        {
            isCode = true;
            if (Regex.IsMatch(label, @"\b(comment|reply|review)\b") && !Regex.IsMatch(label, @"\b(editor|code|input)\b")) { isComment = true; return SurfaceKind.Comment; }
            return SurfaceKind.Code;
        }
        if (app is "Intercom" or "Zendesk" || Regex.IsMatch(titleLower + " " + label, @"\b(ticket|support reply|reply to customer|conversation)\b") && Regex.IsMatch(label, @"\b(reply|respond|message)\b"))
            return SurfaceKind.Ticket;
        if (app is "WhatsApp" or "Telegram" or "Discord" || Regex.IsMatch(titleLower, @"\b(signal|messenger|direct message)\b") && (element.IsChatInput || ChatPlaceholder.IsMatch(label)))
            return SurfaceKind.Dm;
        if (EmailTitle.IsMatch(windowTitle) || (app is "Gmail" or "Outlook" or "Word") && (Regex.IsMatch(label, @"\b(to|recipients?|subject|body|compose|message body)\b") || element.IsChatInput || Regex.IsMatch(windowTitle, @"\b(new message|compose|reply|forward)\b", RegexOptions.IgnoreCase)))
            return SurfaceKind.Email;
        if (app is "Gmail" or "Outlook" && EmailTitle.IsMatch(windowTitle)) return SurfaceKind.Email;
        if (Regex.IsMatch(label, @"\b(comment|add a note|leave a reply)\b") && !element.IsChatInput) { isComment = true; return SurfaceKind.Comment; }
        if (element.IsChatInput || ChatPlaceholder.IsMatch(label) || (MeetingApps.Any(m => app.ToLowerInvariant().Contains(m)) && element.IsEditable)) return SurfaceKind.Chat;
        if (SearchPlaceholder.IsMatch(label) && !element.IsMultiline && Regex.IsMatch(label, @"\bsearch\b")) return SurfaceKind.Search;
        if (CommentPlaceholder.IsMatch(label)) { isComment = true; return SurfaceKind.Comment; }
        return SurfaceKind.Form;
    }

    /// <summary>Pure detector used by the service and by tests (no I/O).</summary>
    public static SurfaceScanResult ScanState(ScreenState state, bool includeScreenOcr, double minConfidence, IReadOnlyList<string>? appFilter = null, string conversationTranscript = "")
    {
        var result = new SurfaceScanResult { ScannedAtUtc = DateTime.UtcNow };
        var process = (state.ProcessName ?? string.Empty).ToLowerInvariant();
        var processNoExt = process.Replace(".exe", string.Empty);
        var app = AppFromProcess(state.ProcessName, state.ActiveWindowTitle);
        if (appFilter is { Count: > 0 } && !appFilter.Any(a => app.Equals(a, StringComparison.OrdinalIgnoreCase) || app.Contains(a, StringComparison.OrdinalIgnoreCase) || (state.ActiveWindowTitle ?? string.Empty).Contains(a, StringComparison.OrdinalIgnoreCase)))
            return result;

        var processBlock = AutoTypeBlocklist.MatchProcess(processNoExt, state.ActiveWindowTitle);
        var surfaceBlock = AutoTypeBlocklist.MatchSurface($"{app} {state.ActiveWindowTitle}");
        var elements = state.InteractiveElements ?? new List<ElementInfo>();
        var conversation = TextUtils.TruncateChars(state.VisibleText ?? state.UiaText ?? string.Empty, 3000);
        var lastQuestion = ExtractLastQuestion(state.VisibleText + "\n" + state.UiaText);

        var editable = elements
            .Where(e => e.IsEditable && !e.IsOffscreen && !e.Bounds.IsEmpty)
            .OrderByDescending(e => e.IsFocused)
            .ThenByDescending(e => e.IsChatInput)
            .Take(8)
            .ToList();

        // Auxiliary fields: recipient / subject for email composers.
        string recipient = string.Empty, subject = string.Empty;
        foreach (var e in elements.Where(e => e.IsEditable && !e.IsPassword))
        {
            var n = (e.Name + " " + e.AutomationId).Trim();
            if (recipient.Length == 0 && Regex.IsMatch(n, @"^(to|recipient|recipients|to recipients)$", RegexOptions.IgnoreCase)) recipient = e.CurrentValue.Length > 0 ? e.CurrentValue : n;
            if (subject.Length == 0 && Regex.IsMatch(n, @"^subject$", RegexOptions.IgnoreCase)) subject = e.CurrentValue;
        }
        if (subject.Length == 0)
        {
            var sm = SubjectLine.Match(state.ActiveWindowTitle ?? string.Empty);
            if (sm.Success) subject = sm.Groups[1].Value.Trim();
        }

        // Send control lookup.
        ElementInfo? sendControl = null;
        foreach (var e in elements.Where(e => e.IsEnabled && !e.Bounds.IsEmpty && (e.Type.Contains("Button", StringComparison.OrdinalIgnoreCase) || e.Type.Contains("Hyperlink", StringComparison.OrdinalIgnoreCase))))
        {
            if (SendButtonName.IsMatch(TextUtils.NormalizeWhitespace(e.Name))) { sendControl = e; break; }
        }
        if (sendControl is null && app is "Slack" or "WhatsApp" or "Telegram" or "Discord" or "Microsoft Teams")
            sendControl = elements.FirstOrDefault(e => e.IsEnabled && Regex.IsMatch(e.Name, @"^(send|send now)$", RegexOptions.IgnoreCase));

        foreach (var el in editable)
        {
            var titleLower = (state.ActiveWindowTitle ?? string.Empty).ToLowerInvariant();
            var kind = ClassifyKind(processNoExt, state.ActiveWindowTitle ?? string.Empty, app, el, out var isComment, out var isCode);
            var surfaceType = kind switch
            {
                SurfaceKind.Terminal => SurfaceTypes.Terminal,
                SurfaceKind.Code => SurfaceTypes.CodeEditor,
                SurfaceKind.Email => SurfaceTypes.EmailCompose,
                SurfaceKind.Ticket => SurfaceTypes.TicketReply,
                SurfaceKind.Dm => SurfaceTypes.Dm,
                SurfaceKind.Comment => SurfaceTypes.CommentBox,
                SurfaceKind.Chat => SurfaceTypes.ChatInput,
                SurfaceKind.Search => SurfaceTypes.SearchBox,
                _ => SurfaceTypes.Unknown
            };

            var fieldBlock = AutoTypeBlocklist.MatchField($"{el.Name} {el.Placeholder} {el.HelpText} {el.AutomationId} {el.CurrentValue}");
            if (el.IsPassword && fieldBlock is null) fieldBlock = "hard block: password field";
            var blockReason = fieldBlock ?? processBlock ?? surfaceBlock ?? string.Empty;
            if (kind == SurfaceKind.Search) blockReason = fieldBlock ?? string.Empty; // search boxes are not answer surfaces unless protected

            string pending = string.Empty, pendingSource = "thread";
            if (kind == SurfaceKind.Email)
            {
                pending = lastQuestion.Length > 0 ? lastQuestion : string.Empty;
                pendingSource = lastQuestion.Length > 0 ? "thread" : "form_label";
            }
            else if (kind == SurfaceKind.Form)
            {
                var label = TextUtils.NormalizeWhitespace(el.Name + " " + el.Placeholder);
                pending = lastQuestion.Length > 0 && lastQuestion.Length <= 400 ? lastQuestion : label;
                pendingSource = lastQuestion.Length > 0 ? "thread" : "form_label";
            }
            else
            {
                pending = lastQuestion.Length > 0 ? lastQuestion : string.Empty;
                pendingSource = lastQuestion.Length > 0 ? "bubble" : "thread";
            }
            if (conversationTranscript.Length > 0 && pending.Length == 0)
            {
                var tq = ExtractLastQuestion(conversationTranscript);
                if (tq.Length > 0) { pending = tq; pendingSource = "thread"; }
            }

            var fieldId = !string.IsNullOrWhiteSpace(el.AutomationId) ? el.AutomationId.Trim()
                : !string.IsNullOrWhiteSpace(el.RuntimeId) ? el.RuntimeId.Trim()
                : Hashing.ShortHash($"{app}|{surfaceType}|{el.Bounds}|{el.Name}");

            var confidence = 0.5;
            if (el.IsEditable) confidence += 0.1;
            if (!el.IsOffscreen && !el.Bounds.IsEmpty) confidence += 0.05;
            if (el.IsChatInput) confidence += 0.15;
            if (kind is not (SurfaceKind.Form or SurfaceKind.Search)) confidence += 0.1;
            if (pending.Length > 0) confidence += 0.1;
            if (el.IsFocused) confidence += 0.05;
            if (string.IsNullOrWhiteSpace(pending) && kind is SurfaceKind.Search) confidence -= 0.2;
            confidence = Math.Clamp(confidence, 0.1, 0.97);
            if (fieldBlock is not null || el.IsPassword) confidence = Math.Max(confidence, 0.5); // blocked surfaces are still reported
            if (confidence < minConfidence && !el.IsFocused && blockReason.Length == 0) continue;

            result.Surfaces.Add(new QuestionSurface
            {
                SurfaceId = Hashing.ShortHash($"{app}|{processNoExt}|{surfaceType}|{fieldId}|{el.Bounds.X},{el.Bounds.Y}"),
                App = app,
                ProcessName = processNoExt,
                WindowTitle = state.ActiveWindowTitle ?? string.Empty,
                SurfaceType = surfaceType,
                FieldId = fieldId,
                Bounds = el.Bounds,
                IsEditable = el.IsEditable,
                IsPassword = el.IsPassword,
                IsMultiline = el.IsMultiline,
                Placeholder = el.Placeholder ?? string.Empty,
                CurrentValue = el.CurrentValue ?? string.Empty,
                Labels = new List<string> { el.Name ?? string.Empty, el.Placeholder ?? string.Empty, el.HelpText ?? string.Empty, el.AutomationId ?? string.Empty }.Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
                ConversationContext = conversation,
                PendingQuestion = pending,
                PendingQuestionSource = pendingSource,
                Confidence = Math.Round(confidence, 3),
                IsHardBlocked = blockReason.Length > 0,
                HardBlockReason = blockReason,
                IsTerminal = kind == SurfaceKind.Terminal,
                IsCodeEditor = isCode,
                IsCommentContext = isComment,
                Recipient = kind == SurfaceKind.Email ? recipient : string.Empty,
                Subject = kind == SurfaceKind.Email ? subject : string.Empty,
                HasSendControl = sendControl is not null,
                SendControlLabel = sendControl?.Name ?? string.Empty,
                SendControlBounds = sendControl?.Bounds,
                LastSeenUtc = DateTime.UtcNow,
                LastConfidence = Math.Round(confidence, 3)
            });
        }

        // OCR fallback: when UIA exposes no editable field, derive a low-confidence surface from OCR text.
        if (result.Surfaces.Count == 0 && includeScreenOcr && (processBlock is null && surfaceBlock is null))
        {
            var ocr = state.VisibleText ?? state.OcrText ?? string.Empty;
            var ocrQuestion = ExtractLastQuestion(ocr);
            var looksLikeInput = ocrQuestion.Length > 0 && (ocr.Contains('?') || Regex.IsMatch(ocr, @"\b(reply|message|type|answer)\b", RegexOptions.IgnoreCase));
            if (looksLikeInput || state.OcrText.Length > 0)
            {
                var bounds = state.WindowBounds.IsEmpty ? state.ScreenBounds : state.WindowBounds;
                var fallbackBounds = new RectI(bounds.X + 40, Math.Max(bounds.Y, bounds.Bottom - 140), Math.Max(200, bounds.Width - 80), 48);
                var focused = state.FocusedElement;
                if (focused is not null && !focused.Bounds.IsEmpty) fallbackBounds = focused.Bounds;
                var fieldBlock = AutoTypeBlocklist.MatchField(ocrQuestion + " " + state.ActiveWindowTitle);
                var isTerminal = TerminalProcesses.Contains(processNoExt) || TerminalTitle.IsMatch(state.ActiveWindowTitle ?? string.Empty);
                var isEmail = EmailTitle.IsMatch(state.ActiveWindowTitle ?? string.Empty);
                var isCode = CodeProcesses.Contains(processNoExt) || CodeTitle.IsMatch(state.ActiveWindowTitle ?? string.Empty);
                var surfaceType = isTerminal ? SurfaceTypes.Terminal : isCode ? SurfaceTypes.CodeEditor : isEmail ? SurfaceTypes.EmailCompose : SurfaceTypes.Unknown;
                result.Surfaces.Add(new QuestionSurface
                {
                    SurfaceId = Hashing.ShortHash($"{app}|{processNoExt}|ocr|{surfaceType}|{fallbackBounds.X},{fallbackBounds.Y}"),
                    App = app,
                    ProcessName = processNoExt,
                    WindowTitle = state.ActiveWindowTitle ?? string.Empty,
                    SurfaceType = surfaceType,
                    FieldId = "ocr-fallback",
                    Bounds = fallbackBounds,
                    IsEditable = true,
                    IsMultiline = true,
                    Placeholder = string.Empty,
                    CurrentValue = string.Empty,
                    Labels = new List<string> { state.ActiveWindowTitle ?? string.Empty },
                    ConversationContext = TextUtils.TruncateChars(ocr, 3000),
                    PendingQuestion = ocrQuestion,
                    PendingQuestionSource = "thread",
                    Confidence = 0.35,
                    IsHardBlocked = fieldBlock is not null,
                    HardBlockReason = fieldBlock ?? string.Empty,
                    IsTerminal = isTerminal,
                    IsCodeEditor = isCode,
                    Recipient = recipient,
                    Subject = subject,
                    HasSendControl = false,
                    LastSeenUtc = DateTime.UtcNow,
                    LastConfidence = 0.35
                });
                result.UsedOcrFallback = true;
            }
        }

        result.Surfaces = result.Surfaces.OrderByDescending(s => s.Confidence).Take(6).ToList();
        return result;
    }

    /// <summary>Finds the most recent question-like line/sentence in visible text.</summary>
    public static string ExtractLastQuestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lines = text.Split('\n').Select(l => TextUtils.NormalizeWhitespace(l)).Where(l => l.Length >= 8).ToList();
        for (var i = lines.Count - 1; i >= 0 && i >= lines.Count - 25; i--)
        {
            var line = lines[i];
            if (line.Contains('?'))
            {
                var q = Regex.Match(line, @"[^.!?\n]*\?");
                var candidate = q.Success ? q.Value.Trim() : line;
                if (candidate.Length is >= 8 and <= 400) return candidate;
                return TextUtils.TruncateChars(line, 300);
            }
        }
        // Fallback: last sentence that matches question forms without a question mark.
        var sentences = TextUtils.Sentences(text).Where(s => s.Length is >= 12 and <= 400).ToList();
        for (var i = sentences.Count - 1; i >= 0 && i >= sentences.Count - 12; i--)
            if (Regex.IsMatch(sentences[i], @"^(what|why|how|when|where|who|which|can you|could you|would you|do you|did you|tell me|explain|describe|walk me through|answer|solve|write|implement)\b", RegexOptions.IgnoreCase))
                return sentences[i].Trim();
        return string.Empty;
    }
}
