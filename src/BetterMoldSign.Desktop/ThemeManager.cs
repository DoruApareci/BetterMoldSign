using System.Windows;

namespace BetterMoldSign.Desktop;

public static class ThemeManager
{
    public static void Apply(string preference)
    {
        // The platform owns system-theme changes, accent colors and high-contrast overrides.
#pragma warning disable WPF0001 // ThemeMode is supplied by the pinned .NET 11 WPF runtime.
        ThemeMode mode = preference switch
        {
            "System" => ThemeMode.System,
            "Light" => ThemeMode.Light,
            "Dark" => ThemeMode.Dark,
            _ => throw new ArgumentException("Choose System, Light or Dark.", nameof(preference))
        };
        if (Application.Current is { } application) application.ThemeMode = mode;
#pragma warning restore WPF0001
    }
}
