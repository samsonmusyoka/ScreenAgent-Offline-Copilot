using System.Diagnostics;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>Merges OCR and UIA data into one ScreenState and keeps a rolling 30-second history.</summary>
public sealed class ScreenReaderService : IScreenCaptureService
{
    private readonly ICaptureFrameSource _capture;
    private readonly IUiaProvider _uia;
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private readonly LinkedList<CaptureSnapshot> _history = new();
    private ScreenState? _lastState;
    private CapturedFrame? _lastFrame;

    public ScreenState? LastState { get { lock (_gate) return _lastState; } }
    public CapturedFrame? LastFrame { get { lock (_gate) return _lastFrame; } }

    public ScreenReaderService(ICaptureFrameSource capture, IUiaProvider uia, SettingsService settings, IAppLogger logger)
    {
        _capture = capture;
        _uia = uia;
        _settings = settings;
        _logger = logger;
    }

    public Task<CapturedFrame> CaptureFrameAsync(bool includeOcr, CancellationToken ct = default) =>
        _capture.CaptureFrameAsync(includeOcr, ct);

    public async Task<ScreenState> GetStateAsync(bool refresh = true, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!refresh && _lastState is not null) return _lastState;
        }

        var frame = await _capture.CaptureFrameAsync(true, ct).ConfigureAwait(false);
        UiaSnapshot snapshot;
        try
        {
            snapshot = await Task.Run(_uia.Capture, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            snapshot = new UiaSnapshot { Error = ex.Message };
        }
        var state = Merge(frame, snapshot);
        lock (_gate)
        {
            _lastFrame = frame;
            _lastState = state;
            _history.AddLast(new CaptureSnapshot { Frame = frame, Screen = state, AtUtc = DateTime.UtcNow });
            var cutoff = DateTime.UtcNow.AddSeconds(-30);
            while (_history.Count > 0 && _history.First!.Value.AtUtc < cutoff) _history.RemoveFirst();
            while (_history.Count > 60) _history.RemoveFirst();
        }
        return state;
    }

    public ScreenState Merge(CapturedFrame frame, UiaSnapshot snapshot)
    {
        var state = new ScreenState
        {
            ActiveWindowTitle = snapshot.ActiveWindowTitle,
            ProcessName = snapshot.ProcessName,
            ProcessId = snapshot.ProcessId,
            Url = snapshot.Url,
            OcrText = frame.OcrText,
            UiaText = snapshot.Text,
            VisibleText = string.Join("\n", new[] { snapshot.Text, frame.OcrText }.Where(t => !string.IsNullOrWhiteSpace(t))),
            InteractiveElements = snapshot.Elements,
            FocusedElement = snapshot.FocusedElement,
            CapturedAtUtc = DateTime.UtcNow,
            ScreenBounds = frame.Bounds,
            WindowBounds = snapshot.WindowBounds,
            UiaError = snapshot.Error,
            OcrError = frame.OcrError,
            CaptureError = frame.PngBytes.Length == 0 ? "Empty capture." : string.Empty
        };
        if (!string.IsNullOrWhiteSpace(snapshot.Error)) _logger.Log("DEBUG", "UIA snapshot warning: " + snapshot.Error);
        return state;
    }

    public IReadOnlyList<CaptureSnapshot> History(int seconds = 30)
    {
        lock (_gate)
        {
            var cutoff = DateTime.UtcNow.AddSeconds(-seconds);
            return _history.Where(h => h.AtUtc >= cutoff).ToList();
        }
    }

    public async Task<string> ReadAloudTextAsync(CancellationToken ct = default)
    {
        var state = await GetStateAsync(true, ct).ConfigureAwait(false);
        var focus = state.FocusedElement;
        var parts = new List<string>();
        if (focus is not null)
        {
            var label = string.IsNullOrWhiteSpace(focus.Name) ? focus.Type : focus.Name;
            if (!string.IsNullOrWhiteSpace(focus.CurrentValue))
                label += ": " + TextUtils.TruncateChars(focus.CurrentValue, 300);
            parts.Add($"Focused {focus.Type}: {label}.");
        }
        var paragraph = TextUtils.TruncateChars(TextUtils.FirstSentences(state.VisibleText, 3), 600);
        if (!string.IsNullOrWhiteSpace(paragraph)) parts.Add("On screen: " + paragraph);
        return parts.Count > 0 ? string.Join(" ", parts) : "The screen appears to be empty.";
    }
}
