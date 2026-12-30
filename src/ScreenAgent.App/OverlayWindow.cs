using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;
using Orientation = System.Windows.Controls.Orientation;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;

namespace ScreenAgent.App;

public sealed class OverlayWindow : Window
{
    private readonly AppHost _host;
    private readonly TextBlock _answer;
    private readonly TextBlock _pill;
    private readonly StackPanel _confirm;
    private PreparedAnswer? _prepared;

    public OverlayWindow(AppHost host)
    {
        _host = host;
        Title = "System Monitor"; Width = 430; Height = 540; Topmost = true; ShowInTaskbar = false;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Opacity = 0.94;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 20, 38));
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = "ScreenAgent", FontSize = 19, FontWeight = FontWeights.Bold });
        _pill = new TextBlock { Text = "Ready", Opacity = 0.7, Margin = new Thickness(0, 6, 0, 10) }; panel.Children.Add(_pill);
        _answer = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14 }; panel.Children.Add(_answer);
        _confirm = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var type = new Button { Content = "Type" }; type.Click += async (_, _) => { if (_prepared is null) return; await _host.AutoType.ConfirmAsync(_prepared.UndoToken); await _host.AutoType.ExecuteAsync(_prepared.UndoToken); };
        var edit = new Button { Content = "Edit" }; edit.Click += (_, _) => { if (_prepared is not null) { var q = Clipboard.GetText(); _prepared.AnswerText = q; _answer.Text = q; } };
        var skip = new Button { Content = "Skip" }; skip.Click += (_, _) => { if (_prepared is not null) _host.AutoType.CancelAsync(_prepared.UndoToken); _confirm.Visibility = Visibility.Collapsed; };
        _confirm.Children.Add(type); _confirm.Children.Add(edit); _confirm.Children.Add(skip); panel.Children.Add(_confirm);
        Content = panel;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            OverlayNative.SetExStyle(hwnd, OverlayNative.WsExToolWindow | OverlayNative.WsExNoActivate | OverlayNative.WsExLayered);
            OverlayNative.SetCaptureExcluded(hwnd, true);
        };
        _host.AutoAnswer.AutoAnswered += r => Dispatcher.Invoke(() => ShowAnswer(r.Answer?.Text ?? "", null));
        _host.Answers.AnswerProduced += r => Dispatcher.Invoke(() => { if (IsVisible) ShowAnswer(r.Text, null); });
        _host.AutoType.Prepared += e => Dispatcher.Invoke(() => ShowAnswer(e.Prepared.AnswerText, e.Prepared));
        _host.AutoType.StateChanged += () => Dispatcher.Invoke(() => _pill.Text = _host.AutoType.StatusPillText);
    }
    public void ShowAnswer(string text, PreparedAnswer? prepared)
    {
        _answer.Text = text; _prepared = prepared;
        _confirm.Visibility = prepared is null || prepared.Blocked || prepared.PolicyMode == AutoTypeModes.Suggest ? Visibility.Collapsed : Visibility.Visible;
        if (!IsVisible) { Show(); OverlayNative.SetCaptureExcluded(new WindowInteropHelper(this).Handle, true); }
    }
}

public sealed class HotkeyManager : IDisposable
{
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    private readonly IntPtr _hwnd;
    private readonly Dictionary<int, Action> _actions = new();
    private int _next = 1;
    public HotkeyManager(Window window) => _hwnd = new WindowInteropHelper(window).Handle;
    public bool Add(uint modifiers, uint key, Action action) { var id = _next++; if (!RegisterHotKey(_hwnd, id, modifiers, key)) return false; _actions[id] = action; return true; }
    public bool Handle(int id) { if (!_actions.TryGetValue(id, out var a)) return false; a(); return true; }
    public void Dispose() { foreach (var id in _actions.Keys) UnregisterHotKey(_hwnd, id); _actions.Clear(); }
}
