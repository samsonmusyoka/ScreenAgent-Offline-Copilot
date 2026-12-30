using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public sealed class UiaSnapshot
{
    public string ActiveWindowTitle { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public string Url { get; set; } = string.Empty;
    public RectI WindowBounds { get; set; }
    public List<ElementInfo> Elements { get; set; } = new();
    public ElementInfo? FocusedElement { get; set; }
    public string Text { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

public interface IUiaProvider
{
    UiaSnapshot Capture();
}

/// <summary>UI Automation snapshot provider: focused window, interactive controls, chat/form hints and browser URL.</summary>
public sealed class UiaSnapshotProvider : IUiaProvider
{
    private const int MaxElements = 280;
    private const int MaxTextChars = 40000;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    public UiaSnapshot Capture()
    {
        var snapshot = new UiaSnapshot();
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) { snapshot.Error = "No foreground window."; return snapshot; }
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            snapshot.ActiveWindowTitle = sb.ToString();
            GetWindowThreadProcessId(hwnd, out var pid);
            snapshot.ProcessId = (int)pid;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                snapshot.ProcessName = process.ProcessName;
            }
            catch { }
            if (GetWindowRect(hwnd, out var rect))
                snapshot.WindowBounds = new RectI(rect.Left, rect.Top, Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));

            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) { snapshot.Error = "UIA root unavailable."; return snapshot; }

            ElementInfo? focusedInfo = null;
            try
            {
                var focused = AutomationElement.FocusedElement;
                if (focused is not null) focusedInfo = Describe(focused, snapshot);
            }
            catch { }

            AutomationElementCollection? collection = null;
            try
            {
                collection = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsControlElementProperty, true));
            }
            catch (Exception ex)
            {
                snapshot.Error = "UIA FindAll: " + ex.Message;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var text = new StringBuilder();
            if (collection is not null)
            {
                var count = Math.Min(collection.Count, 1200);
                for (var i = 0; i < count && snapshot.Elements.Count < MaxElements; i++)
                {
                    AutomationElement element;
                    try { element = collection[i]; } catch { continue; }
                    var info = Describe(element, snapshot);
                    if (info is null) continue;
                    if (!seen.Add(info.RuntimeId)) continue;
                    snapshot.Elements.Add(info);
                    if (IsTextual(info.Type) && !string.IsNullOrWhiteSpace(info.Name) && text.Length < MaxTextChars)
                    {
                        if (text.Length > 0) text.Append('\n');
                        text.Append(info.Name);
                    }
                    if (string.Equals(info.RuntimeId, focusedInfo?.RuntimeId, StringComparison.Ordinal)) focusedInfo = info;
                }
            }

            if (focusedInfo is not null)
            {
                snapshot.FocusedElement = focusedInfo;
                if (seen.Add(focusedInfo.RuntimeId)) snapshot.Elements.Insert(0, focusedInfo);
                foreach (var e in snapshot.Elements) e.IsFocused = e.RuntimeId == focusedInfo.RuntimeId;
            }

            snapshot.Text = text.ToString();
            snapshot.Url = ExtractBrowserUrl(snapshot);
        }
        catch (Exception ex)
        {
            snapshot.Error = ex.Message;
        }
        return snapshot;
    }

    private static bool IsTextual(string type) => type is "Text" or "Edit" or "Document" or "Hyperlink" or "ListItem" or "Header" or "Heading";

    private static ElementInfo? Describe(AutomationElement element, UiaSnapshot snapshot)
    {
        try
        {
            var current = element.Current;
            if (current.IsOffscreen) return null;
            var bounds = current.BoundingRectangle;
            if (double.IsInfinity(bounds.X) || double.IsInfinity(bounds.Y) || double.IsNaN(bounds.Width) || double.IsNaN(bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0) return null;
            var type = (current.ControlType?.ProgrammaticName ?? "ControlType.Unknown").Replace("ControlType.", string.Empty);
            var runtimeId = string.Join(".", element.GetRuntimeId() ?? Array.Empty<int>());
            var info = new ElementInfo
            {
                RuntimeId = runtimeId,
                Name = current.Name ?? string.Empty,
                Type = type,
                Bounds = new RectI((int)Math.Round(bounds.X), (int)Math.Round(bounds.Y), (int)Math.Round(bounds.Width), (int)Math.Round(bounds.Height)),
                IsEnabled = current.IsEnabled,
                IsPassword = current.IsPassword,
                IsFocused = current.HasKeyboardFocus,
                AutomationId = current.AutomationId ?? string.Empty,
                HelpText = current.HelpText ?? string.Empty,
                IsOffscreen = current.IsOffscreen
            };

            if (!info.IsPassword)
            {
                try
                {
                    if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var valueObj) && valueObj is ValuePattern valuePattern)
                    {
                        info.CurrentValue = TextLimit(valuePattern.Current.Value, 1000);
                        var readOnly = valuePattern.Current.IsReadOnly;
                        info.IsEditable = !readOnly;
                    }
                }
                catch { }
            }
            if (type == "Edit" && !info.IsPassword) info.IsEditable = true;
            if (type == "Document" && !info.IsPassword) info.IsEditable = info.IsEditable || current.IsKeyboardFocusable;

            info.Placeholder = !string.IsNullOrWhiteSpace(info.HelpText)
                ? info.HelpText
                : (string.IsNullOrWhiteSpace(info.CurrentValue) && !string.IsNullOrWhiteSpace(info.Name) ? info.Name : string.Empty);

            var windowContext = $"{snapshot.ActiveWindowTitle} {snapshot.ProcessName}".ToLowerInvariant();
            var isChatWindow = windowContext.Contains("slack") || windowContext.Contains("discord") || windowContext.Contains("teams") ||
                               windowContext.Contains("whatsapp") || windowContext.Contains("telegram") || windowContext.Contains("messenger") ||
                               windowContext.Contains("intercom") || windowContext.Contains("chat");
            var placeholder = info.Placeholder.ToLowerInvariant();
            info.IsChatInput = info.IsEditable && (isChatWindow && (type == "Edit" || type == "Document" || type == "ComboBox") ||
                                                   placeholder.Contains("message") || placeholder.Contains("type a message") || placeholder.Contains("reply"));
            return info;
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractBrowserUrl(UiaSnapshot snapshot)
    {
        var process = snapshot.ProcessName.ToLowerInvariant();
        if (!(process is "chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi" or "arc")) return string.Empty;
        foreach (var element in snapshot.Elements)
        {
            if (!element.Type.Equals("Edit", StringComparison.OrdinalIgnoreCase)) continue;
            var name = (element.Name + " " + element.AutomationId).ToLowerInvariant();
            var looksLikeAddress = name.Contains("address") || name.Contains("omnibox") || name.Contains("urlbar") || name.Contains("search or type url") || name.Contains("search or enter");
            if (!looksLikeAddress) continue;
            var value = element.CurrentValue.Trim();
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return value;
            if (value.Contains('.') && !value.Contains(' ')) return "https://" + value;
        }
        return string.Empty;
    }

    private static string TextLimit(string? value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max];
}
