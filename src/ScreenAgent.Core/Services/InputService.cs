using System.Diagnostics;
using System.Drawing;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>SendInput-based keyboard/mouse, media, volume, brightness and window operations.</summary>
public sealed class InputService : IInputSimulator
{
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private const int SwRestore = 9, SwMaximize = 3, SwMinimize = 6;

    public InputService(SettingsService settings, IAppLogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    // ---------- native ----------
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] private struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public INPUTUNION U; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint uCode, uint uMapType);
    [DllImport("user32.dll")] private static extern short VkKeyScanEx(char ch, IntPtr dwhkl);
    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint idThread);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool SwitchToThisWindow(IntPtr hWnd, bool fAltTab);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const uint InputKeyboard = 1;
    private const uint KeyUpFlag = 0x0002, UnicodeFlag = 0x0004, ScanCodeFlag = 0x0008;
    private const uint MouseMove = 0x0001, LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010,
        MiddleDown = 0x0020, MiddleUp = 0x0040, Wheel = 0x0800, HwWheel = 0x01000;
    private const ushort VkReturn = 0x0D, VkBack = 0x08, VkTab = 0x09, VkEscape = 0x1B, VkSpace = 0x20,
        VkControl = 0x11, VkShift = 0x10, VkMenu = 0x12, VkLWin = 0x5B, VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28,
        VkMediaNext = 0xB0, VkMediaPrev = 0xB1, VkMediaStop = 0xB2, VkMediaPlayPause = 0xB3;

    // ---------- mouse ----------
    public async Task MoveMouseAsync(int x, int y, bool smooth = true, CancellationToken ct = default)
    {
        if (!smooth) { SetCursorPos(x, y); return; }
        GetCursorPos(out var start);
        const int steps = 14;
        for (var i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            var t = i / (double)steps;
            var eased = t * t * (3 - 2 * t);
            SetCursorPos((int)Math.Round(start.X + (x - start.X) * eased), (int)Math.Round(start.Y + (y - start.Y) * eased));
            await Task.Delay(5, ct).ConfigureAwait(false);
        }
        SetCursorPos(x, y);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);

    public async Task ClickAsync(int x, int y, string button = "left", int count = 1, CancellationToken ct = default)
    {
        await MoveMouseAsync(x, y, true, ct).ConfigureAwait(false);
        await Task.Delay(25, ct).ConfigureAwait(false);
        var (down, up) = button.ToLowerInvariant() switch
        {
            "right" => (RightDown, RightUp),
            "middle" => (MiddleDown, MiddleUp),
            _ => (LeftDown, LeftUp)
        };
        for (var i = 0; i < Math.Clamp(count, 1, 3); i++)
        {
            mouse_event(down, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(18, ct).ConfigureAwait(false);
            mouse_event(up, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(55, ct).ConfigureAwait(false);
        }
    }

    public Task HoverAsync(int x, int y, CancellationToken ct = default) => MoveMouseAsync(x, y, true, ct);

    public async Task DragAsync(int fromX, int fromY, int toX, int toY, int durationMs, string button = "left", CancellationToken ct = default)
    {
        await MoveMouseAsync(fromX, fromY, true, ct).ConfigureAwait(false);
        var down = button.Equals("right", StringComparison.OrdinalIgnoreCase) ? RightDown : LeftDown;
        var up = button.Equals("right", StringComparison.OrdinalIgnoreCase) ? RightUp : LeftUp;
        mouse_event(down, 0, 0, 0, UIntPtr.Zero);
        try
        {
            var steps = Math.Clamp(durationMs / 12, 8, 120);
            var delay = Math.Max(1, durationMs / steps);
            for (var i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                var t = i / (double)steps;
                SetCursorPos((int)Math.Round(fromX + (toX - fromX) * t), (int)Math.Round(fromY + (toY - fromY) * t));
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        finally { mouse_event(up, 0, 0, 0, UIntPtr.Zero); }
        await Task.Delay(80, ct).ConfigureAwait(false);
    }

    public async Task ScrollAsync(int x, int y, string direction, int amount, CancellationToken ct = default)
    {
        if (x != 0 || y != 0) SetCursorPos(x, y);
        var notches = Math.Clamp(amount <= 0 ? 3 : amount, 1, 60);
        var dir = (direction ?? "down").ToLowerInvariant();
        for (var i = 0; i < notches; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (dir is "left" or "right")
                mouse_event(HwWheel, 0, 0, (dir == "right" ? 1 : -1) * 120, UIntPtr.Zero);
            else
                mouse_event(Wheel, 0, 0, (dir is "up" or "top" ? 1 : -1) * 120, UIntPtr.Zero);
            await Task.Delay(28, ct).ConfigureAwait(false);
        }
    }

    // ---------- keyboard ----------
    public async Task TypeTextAsync(string text, bool humanized = false, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!humanized)
        {
            await SendInstantAsync(text, ct).ConfigureAwait(false);
            return;
        }
        var s = _settings.Current.Stealth;
        await TypeAsync(text, new AutoTypeTypingOptions { Mode = "human", Wpm = s.Wpm, TypoRate = s.TypoRate }, ct).ConfigureAwait(false);
    }

    public async Task TypeAsync(string text, AutoTypeTypingOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (options.Mode == "instant")
        {
            await SendInstantAsync(text, ct).ConfigureAwait(false);
            return;
        }
        var plan = HumanizedTypingPlanner.Build(text, options.Wpm, options.TypoRate, options.Mode == "tap");
        foreach (var ev in plan.Events)
        {
            ct.ThrowIfCancellationRequested();
            if (ev.DelayBeforeMs > 0) await Task.Delay(ev.DelayBeforeMs, ct).ConfigureAwait(false);
            switch (ev.Kind)
            {
                case "char": SendUnicodeChar(ev.Text[0]); break;
                case "backspace": TapKey(VkBack); break;
                case "key" when ev.VirtualKey == "ENTER": TapKey(VkReturn); break;
            }
        }
    }

    public async Task ReplaceFieldAsync(string text, AutoTypeTypingOptions options, CancellationToken ct = default)
    {
        await SelectAllAsync(ct).ConfigureAwait(false);
        await Task.Delay(40, ct).ConfigureAwait(false);
        TapKey(VkBack);
        await Task.Delay(40, ct).ConfigureAwait(false);
        await TypeAsync(text, options, ct).ConfigureAwait(false);
    }

    private async Task SendInstantAsync(string text, CancellationToken ct)
    {
        foreach (var ch in text)
        {
            ct.ThrowIfCancellationRequested();
            if (ch is '\n' or '\r') TapKey(VkReturn);
            else SendUnicodeChar(ch);
            if (text.Length < 80) await Task.Delay(2, ct).ConfigureAwait(false);
        }
    }

    private static void SendUnicodeChar(char ch)
    {
        var inputs = new[]
        {
            new INPUT { type = InputKeyboard, U = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = UnicodeFlag } } },
            new INPUT { type = InputKeyboard, U = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = UnicodeFlag | KeyUpFlag } } }
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void TapKey(ushort vk)
    {
        var inputs = new[]
        {
            new INPUT { type = InputKeyboard, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = 0 } } },
            new INPUT { type = InputKeyboard, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = KeyUpFlag } } }
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void KeyDown(ushort vk) => SendInput(1, new[]
    {
        new INPUT { type = InputKeyboard, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0) } } }
    }, Marshal.SizeOf<INPUT>());

    private static void KeyUp(ushort vk) => SendInput(1, new[]
    {
        new INPUT { type = InputKeyboard, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = KeyUpFlag } } }
    }, Marshal.SizeOf<INPUT>());

    public Task PressKeyAsync(string keys, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(keys)) PressCombo(keys);
        return Task.CompletedTask;
    }

    public async Task HotkeySequenceAsync(IReadOnlyList<string> sequence, CancellationToken ct = default)
    {
        foreach (var raw in sequence)
        {
            ct.ThrowIfCancellationRequested();
            var item = raw.Trim();
            if (item.StartsWith("wait:", StringComparison.OrdinalIgnoreCase) && int.TryParse(item[5..], out var ms))
                await Task.Delay(Math.Clamp(ms, 0, 60000), ct).ConfigureAwait(false);
            else if (!string.IsNullOrWhiteSpace(item))
            {
                PressCombo(item);
                await Task.Delay(80, ct).ConfigureAwait(false);
            }
        }
    }

    public void PressCombo(string combo)
    {
        var tokens = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var modifiers = new List<ushort>();
        var shiftFromChar = false;
        ushort key = 0;
        foreach (var token in tokens)
        {
            var t = token.ToUpperInvariant();
            if (t is "CTRL" or "CONTROL") modifiers.Add(VkControl);
            else if (t is "SHIFT") modifiers.Add(VkShift);
            else if (t is "ALT" or "MENU") modifiers.Add(VkMenu);
            else if (t is "WIN" or "WINDOWS" or "LWIN" or "META") modifiers.Add(VkLWin);
            else
            {
                (key, shiftFromChar) = ResolveKey(token);
                if (key == 0) throw new ArgumentException($"Unknown key '{token}' in '{combo}'.");
            }
        }
        if (key == 0) return;
        var hold = new List<ushort>(modifiers);
        if (shiftFromChar && !hold.Contains(VkShift)) hold.Add(VkShift);
        foreach (var m in hold.Distinct()) KeyDown(m);
        TapKey(key);
        for (var i = hold.Count - 1; i >= 0; i--) KeyUp(hold[i]);
    }

    private static (ushort vk, bool shift) ResolveKey(string token)
    {
        var t = token.ToUpperInvariant();
        ushort? named = t switch
        {
            "ENTER" or "RETURN" => 0x0D, "TAB" => 0x09, "ESC" or "ESCAPE" => 0x1B, "SPACE" => 0x20,
            "BACKSPACE" or "BACK" or "BKSP" => 0x08, "DELETE" or "DEL" => 0x2E, "INSERT" or "INS" => 0x2D,
            "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27, "HOME" => 0x24, "END" => 0x23,
            "PAGEUP" or "PRIOR" => 0x21, "PAGEDOWN" or "NEXT" => 0x22, "CAPSLOCK" => 0x14, "PRINTSCREEN" => 0x2C,
            "F1" => 0x70, "F2" => 0x71, "F3" => 0x72, "F4" => 0x73, "F5" => 0x74, "F6" => 0x75,
            "F7" => 0x76, "F8" => 0x77, "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
            "MEDIA_PLAY_PAUSE" or "PLAYPAUSE" => VkMediaPlayPause, "MEDIA_NEXT" => VkMediaNext,
            "MEDIA_PREV" => VkMediaPrev, "MEDIA_STOP" => VkMediaStop, "VOLUME_MUTE" => 0xAD, "VOLUME_UP" => 0xAF, "VOLUME_DOWN" => 0xAE,
            _ => null
        };
        if (named.HasValue) return (named.Value, false);
        if (token.Length == 1)
        {
            var scan = VkKeyScanEx(token[0], GetKeyboardLayout(0));
            if (scan != -1)
                return ((ushort)(scan & 0xFF), (scan & 0x100) != 0);
        }
        if (t.Length == 1 && char.IsLetterOrDigit(t[0])) return (t[0], false);
        return (0, false);
    }

    // ---------- clipboard / edit ----------
    public Task SelectAllAsync(CancellationToken ct = default) { PressCombo("CTRL+A"); return Task.CompletedTask; }
    public Task ClearFieldAsync(CancellationToken ct = default) { PressCombo("CTRL+A"); TapKey(VkBack); return Task.CompletedTask; }
    public Task PasteAsync(CancellationToken ct = default) { PressCombo("CTRL+V"); return Task.CompletedTask; }
    public Task CopyAsync(CancellationToken ct = default) { PressCombo("CTRL+C"); return Task.CompletedTask; }
    public Task CutAsync(CancellationToken ct = default) { PressCombo("CTRL+X"); return Task.CompletedTask; }

    public async Task ClipboardSetAsync(string text, CancellationToken ct = default)
    {
        await Task.Run(() => StaRunner.Run(() => SetClipboardWithRetry(text)), ct).ConfigureAwait(false);
    }

    public async Task<string> ClipboardGetAsync(CancellationToken ct = default) =>
        await Task.Run(() => StaRunner.Run(GetClipboardWithRetry), ct).ConfigureAwait(false);

    private static void SetClipboardWithRetry(string text)
    {
        for (var i = 0; i < 4; i++)
        {
            try { System.Windows.Clipboard.SetText(text ?? string.Empty); return; }
            catch (COMException) when (i < 3) { Thread.Sleep(45); }
        }
    }

    private static string GetClipboardWithRetry()
    {
        for (var i = 0; i < 4; i++)
        {
            try { return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : string.Empty; }
            catch (COMException) when (i < 3) { Thread.Sleep(45); }
        }
        return string.Empty;
    }

    // ---------- media / volume / brightness ----------
    public async Task MediaAsync(string action, int seconds = 15, CancellationToken ct = default)
    {
        switch ((action ?? "toggle").ToLowerInvariant())
        {
            case "play": case "pause": case "toggle": TapKey(VkMediaPlayPause); break;
            case "next": TapKey(VkMediaNext); break;
            case "previous": case "prev": TapKey(VkMediaPrev); break;
            case "stop": TapKey(VkMediaStop); break;
            case "seek":
                var steps = Math.Clamp(Math.Abs(seconds) / 5, 1, 12);
                var key = seconds >= 0 ? "RIGHT" : "LEFT";
                for (var i = 0; i < steps; i++) { PressCombo(key); await Task.Delay(90, ct).ConfigureAwait(false); }
                break;
        }
    }

    public Task VolumeAsync(string action, int? level, CancellationToken ct = default)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var volume = device.AudioEndpointVolume;
            switch ((action ?? "set").ToLowerInvariant())
            {
                case "set": volume.MasterVolumeLevelScalar = (float)Guard.Clamp((level ?? 50) / 100.0, 0, 1); break;
                case "mute": volume.Mute = true; break;
                case "unmute": volume.Mute = false; break;
                case "up":
                    for (var i = 0; i < 5; i++) TapKey(0xAF);
                    break;
                case "down":
                    for (var i = 0; i < 5; i++) TapKey(0xAE);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Log("WARN", "Core Audio volume failed; using media keys", ex);
            if (action is "up" or "down") for (var i = 0; i < 5; i++) TapKey(action == "up" ? (ushort)0xAF : (ushort)0xAE);
        }
        return Task.CompletedTask;
    }

    public Task BrightnessAsync(int level, CancellationToken ct = default)
    {
        level = Guard.Clamp(level, 0, 100);
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            var changed = false;
            foreach (var obj in searcher.Get())
            {
                using var mo = (ManagementObject)obj;
                mo.InvokeMethod("WmiSetBrightness", new object[] { 1, (byte)level });
                changed = true;
            }
            if (!changed) _logger.Log("WARN", "Brightness control is not supported by this display.");
        }
        catch (Exception ex)
        {
            _logger.Log("WARN", "Brightness change failed (internal panel only)", ex);
        }
        return Task.CompletedTask;
    }

    // ---------- windows ----------
    public Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct = default)
    {
        var list = new List<WindowInfo>();
        var fg = GetForegroundWindow();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            string processName;
            try { using var p = Process.GetProcessById((int)pid); processName = p.ProcessName; } catch { processName = string.Empty; }
            list.Add(new WindowInfo { Handle = hwnd, Title = title, ProcessName = processName, ProcessId = (int)pid, IsVisible = true, IsForeground = hwnd == fg });
            return true;
        }, IntPtr.Zero);
        return Task.FromResult<IReadOnlyList<WindowInfo>>(list);
    }

    private static IntPtr FindWindowHandle(string? titleContains, string? processName)
    {
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;
            var titleOk = string.IsNullOrWhiteSpace(titleContains) || title.Contains(titleContains, StringComparison.OrdinalIgnoreCase);
            if (!titleOk) return true;
            if (!string.IsNullOrWhiteSpace(processName))
            {
                GetWindowThreadProcessId(hwnd, out var pid);
                string pname;
                try { using var p = Process.GetProcessById((int)pid); pname = p.ProcessName; } catch { pname = string.Empty; }
                var wanted = processName.Replace(".exe", string.Empty, StringComparison.OrdinalIgnoreCase);
                if (!pname.Equals(wanted, StringComparison.OrdinalIgnoreCase) && !pname.Contains(wanted, StringComparison.OrdinalIgnoreCase)) return true;
            }
            found = hwnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    public Task<bool> FocusWindowAsync(string? titleContains, string? processName, CancellationToken ct = default)
    {
        var hwnd = FindWindowHandle(titleContains, processName);
        if (hwnd == IntPtr.Zero) return Task.FromResult(false);
        if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
        var ok = SetForegroundWindow(hwnd);
        if (!ok) SwitchToThisWindow(hwnd, true);
        return Task.FromResult(true);
    }

    public async Task<bool> LaunchAsync(string path, string? args, bool waitForWindow, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var psi = new ProcessStartInfo { FileName = path, Arguments = args ?? string.Empty, UseShellExecute = true };
        Process? process;
        try { process = Process.Start(psi); }
        catch (Exception ex)
        {
            _logger.Log("WARN", $"Launch failed for '{path}'", ex);
            return false;
        }
        if (process is null) return true;
        if (!waitForWindow) return true;
        for (var i = 0; i < 60; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero) return true;
            }
            catch { }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return true;
    }

    public Task CloseWindowAsync(string? titleContains, CancellationToken ct = default)
    {
        var hwnd = string.IsNullOrWhiteSpace(titleContains) ? GetForegroundWindow() : FindWindowHandle(titleContains, null);
        if (hwnd != IntPtr.Zero) PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
        return Task.CompletedTask;
    }

    public async Task WindowStateAsync(string action, string? titleContains, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(titleContains)) await FocusWindowAsync(titleContains, null, ct).ConfigureAwait(false);
        switch ((action ?? "restore").ToLowerInvariant())
        {
            case "minimize":
                var h1 = string.IsNullOrWhiteSpace(titleContains) ? GetForegroundWindow() : FindWindowHandle(titleContains, null);
                if (h1 != IntPtr.Zero) ShowWindow(h1, SwMinimize);
                break;
            case "maximize":
                var h2 = string.IsNullOrWhiteSpace(titleContains) ? GetForegroundWindow() : FindWindowHandle(titleContains, null);
                if (h2 != IntPtr.Zero) ShowWindow(h2, SwMaximize);
                break;
            case "restore":
                var h3 = string.IsNullOrWhiteSpace(titleContains) ? GetForegroundWindow() : FindWindowHandle(titleContains, null);
                if (h3 != IntPtr.Zero) ShowWindow(h3, SwRestore);
                break;
            case "fullscreen":
                PressCombo("F11");
                break;
            case "tile_left":
                PressCombo("WIN+LEFT");
                break;
            case "tile_right":
                PressCombo("WIN+RIGHT");
                break;
        }
    }

    public Task SwitchAppAsync(CancellationToken ct = default)
    {
        KeyDown((ushort)0x12);
        TapKey(VkTab);
        KeyUp((ushort)0x12);
        return Task.CompletedTask;
    }

    public Task ShowDesktopAsync(CancellationToken ct = default) { PressCombo("WIN+D"); return Task.CompletedTask; }
}
