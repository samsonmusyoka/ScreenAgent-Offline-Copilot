using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public interface IScreenCaptureService
{
    Task<CapturedFrame> CaptureFrameAsync(bool includeOcr, CancellationToken ct = default);
    Task<ScreenState> GetStateAsync(bool refresh = true, CancellationToken ct = default);
    ScreenState? LastState { get; }
    CapturedFrame? LastFrame { get; }
}

public sealed class AutoTypeTypingOptions
{
    public string Mode { get; set; } = "human"; // human | tap | instant
    public int Wpm { get; set; } = 60;
    public double TypoRate { get; set; } = 0.008;
    public bool PauseAfterEnter { get; set; } = true;
}

public interface ITextTyper
{
    Task TypeAsync(string text, AutoTypeTypingOptions options, CancellationToken ct = default);
    Task ReplaceFieldAsync(string text, AutoTypeTypingOptions options, CancellationToken ct = default);
    Task PressKeyAsync(string keys, CancellationToken ct = default);
}

public interface IInputSimulator : ITextTyper
{
    Task MoveMouseAsync(int x, int y, bool smooth = true, CancellationToken ct = default);
    Task ClickAsync(int x, int y, string button = "left", int count = 1, CancellationToken ct = default);
    Task HoverAsync(int x, int y, CancellationToken ct = default);
    Task DragAsync(int fromX, int fromY, int toX, int toY, int durationMs, string button = "left", CancellationToken ct = default);
    Task ScrollAsync(int x, int y, string direction, int amount, CancellationToken ct = default);
    Task TypeTextAsync(string text, bool humanized = false, CancellationToken ct = default);
    Task HotkeySequenceAsync(IReadOnlyList<string> sequence, CancellationToken ct = default);
    Task SelectAllAsync(CancellationToken ct = default);
    Task ClearFieldAsync(CancellationToken ct = default);
    Task PasteAsync(CancellationToken ct = default);
    Task CopyAsync(CancellationToken ct = default);
    Task CutAsync(CancellationToken ct = default);
    Task ClipboardSetAsync(string text, CancellationToken ct = default);
    Task<string> ClipboardGetAsync(CancellationToken ct = default);
    Task MediaAsync(string action, int seconds = 15, CancellationToken ct = default);
    Task VolumeAsync(string action, int? level, CancellationToken ct = default);
    Task BrightnessAsync(int level, CancellationToken ct = default);
    Task<bool> FocusWindowAsync(string? titleContains, string? processName, CancellationToken ct = default);
    Task<bool> LaunchAsync(string path, string? args, bool waitForWindow, CancellationToken ct = default);
    Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct = default);
    Task CloseWindowAsync(string? titleContains, CancellationToken ct = default);
    Task WindowStateAsync(string action, string? titleContains, CancellationToken ct = default);
    Task SwitchAppAsync(CancellationToken ct = default);
    Task ShowDesktopAsync(CancellationToken ct = default);
}

public interface IOverlayController
{
    bool IsVisible { get; }
    bool IsCaptureExcluded { get; }
    bool IsClickThrough { get; }
    double CurrentOpacity { get; }
    void ShowOverlay();
    void HideOverlay();
    void SetOpacity(double opacity);
    void SetClickThrough(bool enabled);
    void SetCaptureExcluded(bool enabled);
    void MoveTo(double x, double y);
    void SetSize(double width, double height);
    void SetTitle(string title);
    void SetOpaqueMode(bool opaque);
    void StartHidden(bool enabled);
    OverlayNativeResult ApplyStealth(bool clickThrough, bool captureExcluded);
}

public sealed class InMemoryOverlayController : IOverlayController
{
    public bool IsVisible { get; private set; } = true;
    public bool IsCaptureExcluded { get; private set; } = true;
    public bool IsClickThrough { get; private set; }
    public double CurrentOpacity { get; private set; } = 0.94;
    public double X { get; private set; } = 60;
    public double Y { get; private set; } = 80;
    public double Width { get; private set; } = 430;
    public double Height { get; private set; } = 620;
    public string Title { get; private set; } = "ScreenAgent";
    public bool OpaqueMode { get; private set; }
    public bool StartHiddenConfigured { get; private set; }
    public OverlayNativeResult? LastStealthResult { get; private set; }

    public void ShowOverlay() => IsVisible = true;
    public void HideOverlay() => IsVisible = false;
    public void SetOpacity(double opacity) => CurrentOpacity = Guard.Clamp(opacity, 0.05, 1.0);
    public void SetClickThrough(bool enabled) => IsClickThrough = enabled;
    public void SetCaptureExcluded(bool enabled) => IsCaptureExcluded = enabled;
    public void MoveTo(double x, double y) { X = x; Y = y; }
    public void SetSize(double width, double height) { Width = width; Height = height; }
    public void SetTitle(string title) => Title = title;
    public void SetOpaqueMode(bool opaque) => OpaqueMode = opaque;
    public void StartHidden(bool enabled) { StartHiddenConfigured = enabled; if (enabled) IsVisible = false; }
    public OverlayNativeResult ApplyStealth(bool clickThrough, bool captureExcluded)
    {
        IsClickThrough = clickThrough;
        IsCaptureExcluded = captureExcluded;
        LastStealthResult = new OverlayNativeResult
        {
            ExStyleApplied = true,
            CaptureAffinityRequested = captureExcluded,
            CaptureAffinityApplied = captureExcluded ? OverlayNative.WdaExcludeFromCapture : OverlayNative.WdaNone,
            ExStyle = OverlayNative.WsExToolWindow | OverlayNative.WsExNoActivate | OverlayNative.WsExLayered | (clickThrough ? OverlayNative.WsExTransparent : 0)
        };
        return LastStealthResult;
    }
}

public sealed class ConfirmationRequest
{
    public string Title { get; set; } = "Confirm action";
    public string Message { get; set; } = string.Empty;
    public string ActionType { get; set; } = string.Empty;
    public string RiskLevel { get; set; } = "high";
    public string Preview { get; set; } = string.Empty;
}

public interface IConfirmationProvider
{
    Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct = default);
}

public sealed class AutoConfirmProvider : IConfirmationProvider
{
    public bool Result { get; set; } = true;
    public List<ConfirmationRequest> Requests { get; } = new();
    public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        return Task.FromResult(Result);
    }
}

public sealed class DenyConfirmationProvider : IConfirmationProvider
{
    public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct = default) => Task.FromResult(false);
}

public sealed class TextInputRecorder : IInputSimulator
{
    public List<string> Calls { get; } = new();
    public string FieldValue { get; set; } = string.Empty;
    public List<string> TypedTexts { get; } = new();
    public int ClickCount { get; private set; }

    public Task MoveMouseAsync(int x, int y, bool smooth = true, CancellationToken ct = default) { Calls.Add($"move:{x},{y}"); return Task.CompletedTask; }
    public Task ClickAsync(int x, int y, string button = "left", int count = 1, CancellationToken ct = default) { ClickCount++; Calls.Add($"click:{x},{y}:{button}:{count}"); return Task.CompletedTask; }
    public Task HoverAsync(int x, int y, CancellationToken ct = default) { Calls.Add($"hover:{x},{y}"); return Task.CompletedTask; }
    public Task DragAsync(int fromX, int fromY, int toX, int toY, int durationMs, string button = "left", CancellationToken ct = default) { Calls.Add("drag"); return Task.CompletedTask; }
    public Task ScrollAsync(int x, int y, string direction, int amount, CancellationToken ct = default) { Calls.Add($"scroll:{direction}:{amount}"); return Task.CompletedTask; }
    public Task TypeTextAsync(string text, bool humanized = false, CancellationToken ct = default) { Calls.Add($"type:{(humanized ? "human" : "instant")}"); TypedTexts.Add(text); FieldValue += text; return Task.CompletedTask; }
    public Task PressKeyAsync(string keys, CancellationToken ct = default) { Calls.Add("key:" + keys); return Task.CompletedTask; }
    public Task HotkeySequenceAsync(IReadOnlyList<string> sequence, CancellationToken ct = default) { Calls.Add("hotkeys:" + string.Join("|", sequence)); return Task.CompletedTask; }
    public Task SelectAllAsync(CancellationToken ct = default) { Calls.Add("select_all"); return Task.CompletedTask; }
    public Task ClearFieldAsync(CancellationToken ct = default) { Calls.Add("clear"); FieldValue = string.Empty; return Task.CompletedTask; }
    public Task PasteAsync(CancellationToken ct = default) { Calls.Add("paste"); return Task.CompletedTask; }
    public Task CopyAsync(CancellationToken ct = default) { Calls.Add("copy"); return Task.CompletedTask; }
    public Task CutAsync(CancellationToken ct = default) { Calls.Add("cut"); return Task.CompletedTask; }
    public string Clipboard { get; private set; } = string.Empty;
    public Task ClipboardSetAsync(string text, CancellationToken ct = default) { Clipboard = text; Calls.Add("clipboard_set"); return Task.CompletedTask; }
    public Task<string> ClipboardGetAsync(CancellationToken ct = default) { Calls.Add("clipboard_get"); return Task.FromResult(Clipboard); }
    public Task MediaAsync(string action, int seconds = 15, CancellationToken ct = default) { Calls.Add("media:" + action); return Task.CompletedTask; }
    public Task VolumeAsync(string action, int? level, CancellationToken ct = default) { Calls.Add($"volume:{action}:{level}"); return Task.CompletedTask; }
    public Task BrightnessAsync(int level, CancellationToken ct = default) { Calls.Add("brightness:" + level); return Task.CompletedTask; }
    public Task<bool> FocusWindowAsync(string? titleContains, string? processName, CancellationToken ct = default) { Calls.Add("focus"); return Task.FromResult(true); }
    public Task<bool> LaunchAsync(string path, string? args, bool waitForWindow, CancellationToken ct = default) { Calls.Add("launch:" + path); return Task.FromResult(true); }
    public Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<WindowInfo>>(Array.Empty<WindowInfo>());
    public Task CloseWindowAsync(string? titleContains, CancellationToken ct = default) { Calls.Add("close"); return Task.CompletedTask; }
    public Task WindowStateAsync(string action, string? titleContains, CancellationToken ct = default) { Calls.Add("window:" + action); return Task.CompletedTask; }
    public Task SwitchAppAsync(CancellationToken ct = default) { Calls.Add("switch"); return Task.CompletedTask; }
    public Task ShowDesktopAsync(CancellationToken ct = default) { Calls.Add("desktop"); return Task.CompletedTask; }

    public Task TypeAsync(string text, AutoTypeTypingOptions options, CancellationToken ct = default)
    {
        Calls.Add($"autotype:{options.Mode}:{options.Wpm}");
        TypedTexts.Add(text);
        FieldValue += text;
        return Task.CompletedTask;
    }

    public Task ReplaceFieldAsync(string text, AutoTypeTypingOptions options, CancellationToken ct = default)
    {
        Calls.Add("replace");
        TypedTexts.Add(text);
        FieldValue = text;
        return Task.CompletedTask;
    }
}
