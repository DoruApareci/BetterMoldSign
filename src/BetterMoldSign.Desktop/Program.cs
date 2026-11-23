using System.IO;
using System.Windows;

namespace BetterMoldSign.Desktop;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var application = new App();
        application.InitializeComponent();
        try { application.Run(new MainWindow(SettingsPath(args))); }
        catch (Exception ex)
        {
            MessageBox.Show($"The desktop app could not open. Check its settings file.\n\n{ex.Message}",
                "BetterMoldSign startup", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string? SettingsPath(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals("--settings", StringComparison.OrdinalIgnoreCase)) continue;
            if (i + 1 >= args.Length || !Path.IsPathFullyQualified(args[i + 1]))
                throw new ArgumentException("The settings file path must be absolute.");
            return args[i + 1];
        }
        return null;
    }
}
