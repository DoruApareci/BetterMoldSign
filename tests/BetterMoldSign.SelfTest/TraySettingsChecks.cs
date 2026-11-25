using System.Drawing;
using System.Net;
using System.Net.Http.Json;
using BetterMoldSign.Core;
using BetterMoldSign.WinUI;
using Microsoft.Data.Sqlite;

internal static class TraySettingsChecks
{
    public static async Task Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "tray-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "profile.db");
            var profile = new ProfileDatabase(path);
            var defaults = new TrayColors("#708090", "#4169E1", "#2E8B57");
            Check(profile.LoadTrayColors() == defaults, "Existing profiles use the original palette.");
            string legacyPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(legacyPath, """{"Signing":{"HttpPort":19480,"HttpsPort":0,"StartServerOnAppLaunch":false,"NativeApiKey":"synthetic-tray-key"}}""");
            profile.ImportLegacySettings(legacyPath);
            Check(profile.LoadTrayColors() == defaults, "Legacy import uses the original palette.");

            using var handler = new FakeHost();
            using var model = new MainViewModel(path, handler);
            await model.InitializeAsync();
            Check(model.IsRunning && model.HasLiveToken, "Synthetic host and direct token are present.");
            int requestsBeforeSave = handler.Requests;
            model.TrayStoppedColor = "#aabbcc";
            model.TrayRunningColor = "#1954FD";
            model.TrayTokenColor = "#F06090";
            model.HttpPort = 29999;
            model.ThemePreference = "Dark";
            model.CustomText = "Unsaved stamp";
            Check(model.SavedTrayColors == defaults && profile.LoadTrayColors() == defaults, "Draft colors do not replace the saved palette.");
            await model.SaveTraySettingsAsync();
            var expected = new TrayColors("#AABBCC", "#1954FD", "#F06090");
            Check(model.Error.Length == 0 && model.SavedTrayColors == expected, "Successful save immediately updates the tray palette.");
            Check(model.IsRunning && model.HasLiveToken && handler.Requests == requestsBeforeSave, "Color save does not touch the running host.");
            var saved = profile.LoadSettings();
            Check(saved.HttpPort == 19480 && saved.ApplicationTheme == "Dark" && saved.PdfSignatureAppearance.CustomText != "Unsaved stamp", "Color save preserves the immediately saved theme and leaves other pages' drafts alone.");
            profile.SaveApplicationTheme("Light");
            profile.SaveServerSettings(saved);
            using var reopened = new MainViewModel(path, new FakeHost());
            Check(reopened.SavedTrayColors == expected && reopened.TrayStoppedColor == expected.Stopped
                && reopened.TrayRunningColor == expected.Running && reopened.TrayTokenColor == expected.Token,
                "Tray colors survive app restart and saves from other pages.");

            foreach (string invalid in new[] { "#12345 ", "#FF123456", "Red", "#12XX35", "#1234" })
            {
                try
                {
                    profile.SaveTrayColors(new("#000000", invalid, "#FFFFFF"));
                    throw new InvalidOperationException("Invalid tray color was saved.");
                }
                catch (ArgumentException) { }
                Check(profile.LoadTrayColors() == expected, "Invalid color save leaves previous colors intact.");
            }
            SetStoredColors(path, """{"Stopped":"#fefefe","Running":1337,"Token":"#ff00 "}""");
            Check(profile.LoadTrayColors() == defaults with { Stopped = "#FEFEFE" }, "Invalid fields fall back independently.");
            SetStoredColors(path, """{"Stopped":"#F0F0F0"}""");
            Check(profile.LoadTrayColors() == defaults with { Stopped = "#F0F0F0" }, "Missing fields fall back independently.");
            SetStoredColors(path, """{"Stopped":"\uD800","Running":"#F0F0F0"}""");
            Check(profile.LoadTrayColors() == defaults with { Running = "#F0F0F0" }, "Malformed escaped text falls back independently.");
            SetStoredColors(path, "{malformed");
            Check(profile.LoadTrayColors() == defaults, "Malformed stored JSON falls back to defaults.");

            foreach (string fill in new[] { expected.Stopped, expected.Running, expected.Token })
            {
                Color color = ColorTranslator.FromHtml(fill);
                using var icon = TrayIcon.CreateImage(color);
                using var bitmap = icon.ToBitmap();
                Check(bitmap.Width == 16 && bitmap.Height == 16, "Tray bitmap dimensions are preserved.");
                Check(bitmap.GetPixel(8, 4).ToArgb() == color.ToArgb(), "Tray circle uses the chosen color.");
                bool hasWhiteCheckMark = Enumerable.Range(0, bitmap.Width * bitmap.Height)
                    .Any(index => bitmap.GetPixel(index % bitmap.Width, index / bitmap.Width).ToArgb() == Color.White.ToArgb());
                Check(bitmap.GetPixel(0, 0).A == 0 && hasWhiteCheckMark,
                    "Tray glyph and transparent corners are preserved.");
            }
            Console.WriteLine("Tray color checks passed.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void SetStoredColors(string path, string json)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE settings SET value=$json WHERE section='tray-colors'";
        command.Parameters.AddWithValue("$json", json);
        command.ExecuteNonQuery();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeHost : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            object response = request.RequestUri!.AbsolutePath switch
            {
                "/v1/host/status" => new { status = "running" },
                "/v1/host/certificates" => new CertificateDiscoveryResult([new CertificateModel { ProviderId = "PCSC:EPASS2003:synthetic" }], "X64", 0, []),
                "/v1/host/cards" => new SmartCardDiscoveryResult([], []),
                _ => throw new InvalidOperationException($"Unexpected fake host request {request.RequestUri}.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }
}
