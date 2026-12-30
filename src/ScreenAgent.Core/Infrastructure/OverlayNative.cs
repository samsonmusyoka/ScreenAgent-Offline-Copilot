using System.Runtime.InteropServices;

namespace ScreenAgent.Core.Infrastructure;

public sealed class OverlayNativeResult
{
    public bool ExStyleApplied { get; set; }
    public bool CaptureAffinityRequested { get; set; }
    public uint CaptureAffinityApplied { get; set; }
    public bool CaptureExcluded => CaptureAffinityApplied == OverlayNative.WdaExcludeFromCapture;
    public bool UsedLegacyMonitorAffinity { get; set; }
    public int ExStyle { get; set; }
}

/// <summary>Win32 helpers that make the overlay non-activating, hidden from Alt+Tab and excluded from capture.</summary>
public static class OverlayNative
{
    public const int GwlExStyle = -20;
    public const int WsExTransparent = 0x00000020;
    public const int WsExToolWindow = 0x00000080;
    public const int WsExAppWindow = 0x00040000;
    public const int WsExLayered = 0x00080000;
    public const int WsExNoActivate = 0x08000000;

    public const uint WdaNone = 0x00000000;
    public const uint WdaMonitor = 0x00000001;
    public const uint WdaExcludeFromCapture = 0x00000011;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint pdwAffinity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int count);

    public static int GetExStyle(IntPtr hwnd) =>
        IntPtr.Size == 8 ? (int)GetWindowLongPtr64(hwnd, GwlExStyle).ToInt64() : GetWindowLong32(hwnd, GwlExStyle);

    public static void SetExStyle(IntPtr hwnd, int style)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(hwnd, GwlExStyle, new IntPtr(style));
        else SetWindowLong32(hwnd, GwlExStyle, style);
    }

    /// <summary>Applies all overlay styles. Call from SourceInitialized, before the first frame is presented.</summary>
    public static OverlayNativeResult ApplyStealth(IntPtr hwnd, bool clickThrough, bool captureExcluded = true)
    {
        var style = GetExStyle(hwnd);
        style |= WsExToolWindow | WsExLayered | WsExNoActivate;
        style &= ~WsExAppWindow;
        if (clickThrough) style |= WsExTransparent; else style &= ~WsExTransparent;
        SetExStyle(hwnd, style);

        var result = new OverlayNativeResult
        {
            ExStyleApplied = true,
            ExStyle = style,
            CaptureAffinityRequested = captureExcluded
        };

        if (captureExcluded)
        {
            // WDA_EXCLUDEFROMCAPTURE is supported on Windows 10 2004+; fall back to WDA_MONITOR (blank) on older builds.
            if (SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture))
            {
                result.CaptureAffinityApplied = WdaExcludeFromCapture;
            }
            else if (SetWindowDisplayAffinity(hwnd, WdaMonitor))
            {
                result.CaptureAffinityApplied = WdaMonitor;
                result.UsedLegacyMonitorAffinity = true;
            }
        }
        else
        {
            SetWindowDisplayAffinity(hwnd, WdaNone);
            result.CaptureAffinityApplied = WdaNone;
        }
        return result;
    }

    public static bool SetClickThrough(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero) return false;
        var style = GetExStyle(hwnd);
        style = enabled ? style | WsExTransparent : style & ~WsExTransparent;
        SetExStyle(hwnd, style);
        return true;
    }

    public static bool SetCaptureExcluded(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!enabled) return SetWindowDisplayAffinity(hwnd, WdaNone);
        return SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture) || SetWindowDisplayAffinity(hwnd, WdaMonitor);
    }
}
