using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using BetterMoldSign.Core;
using BetterMoldSign.Updates;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private UIElement DiagnosticsPage()
    {
        var panel = Stack();
        panel.Children.Add(Breadcrumbs(("App configuration", "app"), ("Diagnostics", "diagnostics")));
        var assembly = Assembly.GetExecutingAssembly();
        string version = assembly.GetName().Version?.ToString(3) ?? "Unknown";
        string informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? version;
        string commit = informational.Contains('+') ? informational[(informational.IndexOf('+') + 1)..] : AppText.Text("Unavailable in this build");
        string build = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(value => value.Key == "BuildNumber")?.Value ?? "local";
        var installed = UpdateInstallation.Installed();
        bool managed = installed is not null && string.Equals(installed.Value.Directory, UpdateInstallation.NormalizeDirectory(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase);
        var details = new List<(string Label, string Value)>
        {
            ("App version", version), ("Build number", build), ("Source revision", commit),
            ("Configuration", assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? AppText.Text("Unknown")),
            ("Installation", managed ? AppText.Text("Per-user Windows Installer") : AppText.Text("Development / standalone copy")),
            ("Installed version", installed?.Version.ToString(3) ?? AppText.Text("Not registered")),
            ("Installed / updated", managed ? ReadInstallationDate() : AppText.Text("Not applicable to this copy")),
            ("App directory", AppContext.BaseDirectory),
            ("Windows", RuntimeInformation.OSDescription),
            ("Runtime", RuntimeInformation.FrameworkDescription),
            ("Architecture", AppText.Format("App {0} · OS {1}", RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture)),
            ("Server", viewModel.IsRunning ? AppText.Text("Running") : AppText.Text("Stopped / unreachable")),
            ("Server endpoint", viewModel.Endpoint),
            ("Token / card", viewModel.HasLiveToken ? AppText.Text("Recognized for signing") : viewModel.HasPresentCard ? AppText.Text("Card present; signing support unconfirmed") : AppText.Text("No direct token/card recognized")),
            ("Certificates", AppText.Format("{0} discovered · {1} eligible and enabled", viewModel.Certificates.DistinctBy(value => value.Sha256).Count(), viewModel.SigningCertificates.DistinctBy(value => value.Sha256).Count())),
            ("Theme", AppText.Format("{0} · effective {1}", viewModel.ThemePreference, root.ActualTheme)),
            ("Configuration database", viewModel.DatabasePath),
            ("Database size", DatabaseSize()), ("Database schema", DatabaseSchema())
        };
        string report = string.Join(Environment.NewLine, details.Select(value => value.Label + ": " + value.Value));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(Button(AppText.Text("Refresh"), async () => { await viewModel.RefreshAsync(liveOnly: true); if (currentModule == "diagnostics") page.Content = DiagnosticsPage(); }));
        actions.Children.Add(Button(AppText.Text("Copy diagnostics"), () => { var content = new DataPackage(); content.SetText(report); Clipboard.SetContent(content); return Task.CompletedTask; }));
        panel.Children.Add(actions);
        foreach (var (label, value) in details)
        {
            var row = new Grid { ColumnSpacing = 20 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var caption = Text(AppText.Text(label)); caption.Opacity = 0.72; row.Children.Add(caption);
            var text = Text(value); text.IsTextSelectionEnabled = true; Grid.SetColumn(text, 1); row.Children.Add(text);
            panel.Children.Add(Card(row));
        }
        return Scroll(panel);
    }

    private string DatabaseSize()
    {
        try
        {
            long bytes = new FileInfo(viewModel.DatabasePath).Length;
            string wal = viewModel.DatabasePath + "-wal";
            if (File.Exists(wal)) bytes += new FileInfo(wal).Length;
            return $"{bytes / 1024d:N1} KiB";
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return AppText.Text("Unavailable"); }
    }

    private string DatabaseSchema()
    {
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = viewModel.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "PRAGMA user_version";
            return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "Unknown";
        }
        catch (SqliteException) { return AppText.Text("Unavailable"); }
    }

    private static string ReadInstallationDate()
    {
        try
        {
            using var uninstall = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is not null)
                foreach (string name in uninstall.GetSubKeyNames())
                {
                    using var product = uninstall.OpenSubKey(name);
                    if (product?.GetValue("DisplayName") is not string display || !string.Equals(display, "BetterMoldSign", StringComparison.OrdinalIgnoreCase)) continue;
                    if (product.GetValue("InstallDate") is string date && DateOnly.TryParseExact(date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                        return AppText.Format("{0} (Windows Installer record)", parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                }
        }
        catch (Exception failure) when (failure is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return AppText.Text("Unavailable in the Windows Installer record");
    }
}
