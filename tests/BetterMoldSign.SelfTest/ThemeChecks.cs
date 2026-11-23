using System.Windows;
using System.Windows.Media;
using BetterMoldSign.Desktop;

internal static class ThemeChecks
{
    public static async Task Run()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new App();
                application.InitializeComponent();
                Exception? failure = null;
                application.Startup += (_, _) =>
                {
                    try { CheckModes(application); }
                    catch (Exception error) { failure = error; }
                    finally { application.Shutdown(); }
                };
                application.Run();
                if (failure is not null) throw failure;
                completed.SetResult();
            }
            catch (Exception error) { completed.SetException(error); }
        }) { IsBackground = true, Name = "Synthetic WPF theme checks" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Console.WriteLine("Light/Dark/System theme resources verified without showing a window or changing Windows settings.");
    }

    private static void CheckModes(App application)
    {
#pragma warning disable WPF0001 // Tests the pinned .NET 11 WPF ThemeMode API.
        ThemeManager.Apply("Light");
        Check(application.ThemeMode == ThemeMode.Light, "Light preference did not apply to the application.");
        Color light = Foreground(application);
        ThemeManager.Apply("Dark");
        Check(application.ThemeMode == ThemeMode.Dark, "Dark preference did not apply to the application.");
        Color dark = Foreground(application);
        if (!SystemParameters.HighContrast) Check(light != dark, "Light and dark modes resolved the same foreground brush.");
        foreach (string key in new[] { "ApplicationBackgroundBrush", "CardBackgroundFillColorDefaultBrush", "ControlStrokeColorDefaultBrush", "AccentFillColorDefaultBrush", "TextOnAccentFillColorPrimaryBrush", "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush" })
            Check(application.TryFindResource(key) is Brush, $"The active theme lacks {key}.");
        ThemeManager.Apply("System");
        Check(application.ThemeMode == ThemeMode.System, "Default preference must follow Windows settings.");
        bool rejected = false;
        try { ThemeManager.Apply("Unsupported"); }
        catch (ArgumentException) { rejected = true; }
        Check(rejected, "Unknown theme preference must be rejected.");
#pragma warning restore WPF0001
    }

    private static Color Foreground(App application) => application.TryFindResource("TextFillColorPrimaryBrush") is SolidColorBrush brush
        ? brush.Color : throw new InvalidOperationException("Fluent foreground resource did not load.");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
