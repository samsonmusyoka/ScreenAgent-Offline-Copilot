using System.Windows;
using Application = System.Windows.Application;

namespace ScreenAgent.App;

public partial class App : Application
{
    public AppHost Host { get; } = new();
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        await Host.InitializeAsync();
        var main = new MainWindow(Host);
        main.Show();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        Host.Dispose();
        base.OnExit(e);
    }
}
