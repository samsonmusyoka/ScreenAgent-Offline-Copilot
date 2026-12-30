using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public sealed class StealthAudit
{
    public bool OverlayVisible { get; set; }
    public bool CaptureExcluded { get; set; }
    public bool ClickThrough { get; set; }
    public bool StartHidden { get; set; }
    public double Opacity { get; set; }
    public string Title { get; set; } = string.Empty;
    public string BenignTitle { get; set; } = string.Empty;
    public int ExStyle { get; set; }
    public bool ExStyleApplied { get; set; }
    public uint CaptureAffinityApplied { get; set; }
    public bool AffinityIsExcludeFromCapture { get; set; }
    public bool ScreenShareWatchActive { get; set; }
    public bool ScreenShareDetected { get; set; }
    public bool HiddenByScreenShare { get; set; }
    public bool HumanizedTyping { get; set; }
    public int Wpm { get; set; }
    public double TypoRate { get; set; }
    public bool TapToType { get; set; }
    public string Summary => $"overlay={(OverlayVisible ? "visible" : "hidden")}, captureExcluded={CaptureExcluded} (affinity=0x{CaptureAffinityApplied:X}), clickThrough={ClickThrough}, " +
                             $"screenShareWatch={ScreenShareWatchActive}, screenShare={ScreenShareDetected}, hiddenByShare={HiddenByScreenShare}, humanizedTyping={HumanizedTyping} ({Wpm} wpm, typos {TypoRate:P1})";
}

/// <summary>
/// Owns invisible-overlay behaviour: capture exclusion (WDA_EXCLUDEFROMCAPTURE), click-through,
/// benign disguise, a stealth audit, and the screen-share watcher that hides the overlay while presenting.
/// </summary>
public sealed class StealthService : IDisposable
{
    private static readonly string[] MeetingProcesses = { "zoom", "teams", "ms-teams", "meet", "webex", "slack", "discord", "skype", "gotomeeting", "bluejeans", "obs64", "obs32", "streamlabs" };
    private static readonly Regex SharingTitle = new(@"\b(sharing|screen ?share|screen sharing|you are sharing|presenting|broadcasting|live)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MeetingTitle = new(@"\b(zoom meeting|zoom webinar|microsoft teams|google meet|meet - |webex|huddle|screen share|sharing)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly SettingsService _settings;
    private readonly IOverlayController _overlay;
    private readonly IInputSimulator _input;
    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private Timer? _watchTimer;
    private bool _autoHide;
    private bool _hiddenByShare;
    private int _polling;

    public event Action<StealthAudit>? AuditChanged;

    public StealthService(SettingsService settings, IOverlayController overlay, IInputSimulator input, IAppLogger logger)
    {
        _settings = settings;
        _overlay = overlay;
        _input = input;
        _logger = logger;
    }

    public bool ScreenShareWatchActive { get { lock (_gate) return _watchTimer is not null; } }
    public bool HiddenByScreenShare { get { lock (_gate) return _hiddenByShare; } }

    /// <summary>Applies the persisted overlay/stealth configuration to the live overlay window.</summary>
    public async Task<StealthAudit> ApplyConfiguredAsync(CancellationToken ct = default)
    {
        var o = _settings.Current.Overlay;
        _overlay.SetOpacity(o.Opacity);
        _overlay.SetTitle(string.IsNullOrWhiteSpace(o.BenignTitle) ? "System Monitor" : o.BenignTitle);
        _overlay.SetOpaqueMode(o.OpaqueMode);
        _overlay.SetClickThrough(o.ClickThrough);
        _overlay.SetCaptureExcluded(o.CaptureExcluded);
        _overlay.ApplyStealth(o.ClickThrough, o.CaptureExcluded);
        _overlay.MoveTo(o.Left, o.Top);
        _overlay.SetSize(o.Width, o.Height);
        _overlay.StartHidden(o.StartHidden);
        if (!o.StartHidden) _overlay.ShowOverlay();
        if (o.ScreenShareAutoHide && _settings.Current.Stealth.AutoHideOnScreenShare) StartScreenShareWatch(true);
        var audit = Audit();
        AuditChanged?.Invoke(audit);
        await Task.CompletedTask.ConfigureAwait(false);
        return audit;
    }

    public async Task<StealthAudit> SetStealthAsync(bool on, CancellationToken ct = default)
    {
        _settings.Update(s =>
        {
            s.Overlay.CaptureExcluded = on;
            s.Stealth.AutoHideOnScreenShare = on ? s.Stealth.AutoHideOnScreenShare : false;
        });
        _overlay.SetCaptureExcluded(on);
        _overlay.ApplyStealth(_settings.Current.Overlay.ClickThrough, on);
        if (on)
        {
            if (!ScreenShareWatchActive) StartScreenShareWatch(true);
            _logger.Log("INFO", "Stealth mode ON: overlay excluded from screen capture.");
        }
        else
        {
            StopScreenShareWatch();
            RestoreAfterShare();
            _logger.Log("INFO", "Stealth mode OFF: overlay is capturable again.");
        }
        var audit = Audit();
        AuditChanged?.Invoke(audit);
        await Task.CompletedTask.ConfigureAwait(false);
        return audit;
    }

    public StealthAudit SetCaptureExcluded(bool enabled)
    {
        _settings.Update(s => s.Overlay.CaptureExcluded = enabled);
        _overlay.SetCaptureExcluded(enabled);
        _overlay.ApplyStealth(_settings.Current.Overlay.ClickThrough, enabled);
        var audit = Audit();
        AuditChanged?.Invoke(audit);
        return audit;
    }

    public StealthAudit SetClickThrough(bool enabled)
    {
        _settings.Update(s => s.Overlay.ClickThrough = enabled);
        _overlay.SetClickThrough(enabled);
        _overlay.ApplyStealth(enabled, _settings.Current.Overlay.CaptureExcluded);
        var audit = Audit();
        AuditChanged?.Invoke(audit);
        return audit;
    }

    public StealthAudit Disguise(string? processName, string? classNameSuffix, string? benignTitle)
    {
        _settings.Update(s =>
        {
            if (!string.IsNullOrWhiteSpace(processName)) s.Overlay.ProcessDisguise = processName!.Trim();
            if (!string.IsNullOrWhiteSpace(classNameSuffix)) s.Overlay.DisguiseClassSuffix = classNameSuffix!.Trim();
            if (!string.IsNullOrWhiteSpace(benignTitle)) s.Overlay.BenignTitle = benignTitle!.Trim();
        });
        _overlay.SetTitle(_settings.Current.Overlay.BenignTitle);
        _logger.Log("INFO", $"Overlay disguise configured: title '{_settings.Current.Overlay.BenignTitle}', process '{_settings.Current.Overlay.ProcessDisguise}'.");
        var audit = Audit();
        AuditChanged?.Invoke(audit);
        return audit;
    }

    public StealthAudit StartScreenShareWatch(bool autoHide = true)
    {
        lock (_gate)
        {
            _autoHide = autoHide;
            _watchTimer ??= new Timer(_ => _ = PollAsync(), null, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2));
        }
        _logger.Log("INFO", $"Screen-share watcher started (autoHide={autoHide}).");
        var audit = Audit();
        AuditChanged?.Invoke(audit);
        return audit;
    }

    public StealthAudit StopScreenShareWatch()
    {
        lock (_gate)
        {
            _watchTimer?.Dispose();
            _watchTimer = null;
            _autoHide = false;
        }
        RestoreAfterShare();
        var audit = Audit();
        AuditChanged?.Invoke(audit);
        return audit;
    }

    /// <summary>Used by tests and the watcher: true when a meeting/sharing window indicates active screen sharing.</summary>
    public static bool DetectScreenShare(IReadOnlyList<WindowInfo> windows)
    {
        foreach (var w in windows)
        {
            if (string.IsNullOrWhiteSpace(w.Title)) continue;
            var process = (w.ProcessName ?? string.Empty).ToLowerInvariant();
            var isMeetingApp = MeetingProcesses.Any(p => process.Contains(p, StringComparison.OrdinalIgnoreCase));
            if (!isMeetingApp) continue;
            if (SharingTitle.IsMatch(w.Title)) return true;
            // Zoom/Teams/Meet use a dedicated "sharing" window or an overlay indicator.
            if (Regex.IsMatch(w.Title, @"\b(screen share|sharing|you are sharing|presentation)\b", RegexOptions.IgnoreCase)) return true;
        }
        return false;
    }

    private async Task PollAsync()
    {
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            var windows = await _input.ListWindowsAsync().ConfigureAwait(false);
            var sharing = DetectScreenShare(windows);
            bool changed;
            lock (_gate)
            {
                changed = sharing != _hiddenByShare;
                if (sharing && _autoHide)
                {
                    _hiddenByShare = true;
                }
                else if (!sharing)
                {
                    _hiddenByShare = false;
                }
            }
            if (sharing && _autoHide)
            {
                if (_overlay.IsVisible)
                {
                    _overlay.HideOverlay();
                    _logger.Log("INFO", "Screen share detected — overlay hidden automatically.");
                }
            }
            else if (!sharing && changed)
            {
                if (_settings.Current.Overlay.CaptureExcluded || !_settings.Current.Overlay.StartHidden) _overlay.ShowOverlay();
                _logger.Log("INFO", "Screen share ended — overlay restored.");
            }
            if (changed) AuditChanged?.Invoke(Audit());
        }
        catch (Exception ex)
        {
            _logger.Log("DEBUG", "Screen-share poll failed: " + ex.Message);
        }
        finally { Interlocked.Exchange(ref _polling, 0); }
    }

    private void RestoreAfterShare()
    {
        bool wasHidden;
        lock (_gate)
        {
            wasHidden = _hiddenByShare;
            _hiddenByShare = false;
        }
        if (wasHidden && !_settings.Current.Overlay.StartHidden) _overlay.ShowOverlay();
    }

    public StealthAudit Audit()
    {
        var s = _settings.Current;
        var last = _overlay is InMemoryOverlayController mem ? mem.LastStealthResult : null;
        var audit = new StealthAudit
        {
            OverlayVisible = _overlay.IsVisible,
            CaptureExcluded = _overlay.IsCaptureExcluded,
            ClickThrough = _overlay.IsClickThrough,
            StartHidden = s.Overlay.StartHidden,
            Opacity = _overlay.CurrentOpacity,
            Title = s.Overlay.BenignTitle,
            BenignTitle = s.Overlay.BenignTitle,
            ExStyle = last?.ExStyle ?? (OverlayNative.WsExToolWindow | OverlayNative.WsExNoActivate | OverlayNative.WsExLayered | (s.Overlay.ClickThrough ? OverlayNative.WsExTransparent : 0)),
            ExStyleApplied = last?.ExStyleApplied ?? true,
            CaptureAffinityApplied = last?.CaptureAffinityApplied ?? (_overlay.IsCaptureExcluded ? OverlayNative.WdaExcludeFromCapture : OverlayNative.WdaNone),
            AffinityIsExcludeFromCapture = (last?.CaptureAffinityApplied ?? (_overlay.IsCaptureExcluded ? OverlayNative.WdaExcludeFromCapture : OverlayNative.WdaNone)) == OverlayNative.WdaExcludeFromCapture,
            ScreenShareWatchActive = ScreenShareWatchActive,
            ScreenShareDetected = _hiddenByShare,
            HiddenByScreenShare = _hiddenByShare,
            HumanizedTyping = s.Stealth.HumanizedTyping,
            Wpm = s.Stealth.Wpm,
            TypoRate = s.Stealth.TypoRate,
            TapToType = s.Stealth.TapToTypeExperimental
        };
        return audit;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _watchTimer?.Dispose();
            _watchTimer = null;
        }
    }
}
