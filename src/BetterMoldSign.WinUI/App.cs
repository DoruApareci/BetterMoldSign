using Microsoft.UI.Xaml;

namespace BetterMoldSign.WinUI;

public sealed partial class App : Application
{
    private MainWindow? window;
    private bool showOnLaunch;

    internal App(bool background, string startupLog)
    {
        showOnLaunch = !background;
        UnhandledException += (_, error) => File.WriteAllText(startupLog, error.Exception.ToString());
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new MainWindow();
        if (showOnLaunch)
            window.ShowWindow();
        await window.InitializeAsync();
    }

    internal void ShowWindow()
    {
        if (window is null)
            showOnLaunch = true;
        else
            window.ShowWindow();
    }
}
