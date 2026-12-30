using System.Windows;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using System.IO;
using ScreenAgent.Core.Services;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;

namespace ScreenAgent.App;

public sealed class UiConfirmationProvider : IConfirmationProvider
{
    private readonly Window _owner;
    public UiConfirmationProvider(Window owner) => _owner = owner;
    public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct = default)
    {
        if (Application.Current.Dispatcher.Invoke(() => Application.Current.MainWindow is null))
            return Task.FromResult(false);
        var accepted = Application.Current.Dispatcher.Invoke(() =>
        {
            var dialog = new ConfirmWindow(request) { Owner = Application.Current.MainWindow };
            dialog.ShowDialog();
            return dialog.Accepted;
        });
        return Task.FromResult(accepted);
    }
}

public sealed class ConfirmWindow : Window
{
    public bool Accepted { get; private set; }
    public ConfirmWindow(ConfirmationRequest request)
    {
        Title = request.Title; Width = 620; Height = 420; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)FindResource("Panel"); Foreground = (System.Windows.Media.Brush)FindResource("Text");
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = request.Message, TextWrapping = TextWrapping.Wrap, FontSize = 15 });
        var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var no = new Button { Content = "Cancel", Width = 100, Margin = new Thickness(8) };
        no.Click += (_, _) => Close();
        var yes = new Button { Content = "Confirm", Width = 100, Margin = new Thickness(8), Background = (System.Windows.Media.Brush)FindResource("Accent") };
        yes.Click += (_, _) => { Accepted = true; Close(); };
        buttons.Children.Add(no); buttons.Children.Add(yes); panel.Children.Add(buttons); Content = panel;
    }
}
