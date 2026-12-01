using System.Text.Json;
using BetterMoldSign.Core;
using Microsoft.Data.Sqlite;

internal static class ProfileMigrationChecks
{
    public static void Run(string directory, byte[] png, string hash)
    {
        string path = Path.Combine(directory, "legacy-v1.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE settings(section TEXT PRIMARY KEY,value TEXT NOT NULL);
                CREATE TABLE machine_state(identity TEXT PRIMARY KEY,value TEXT NOT NULL);
                CREATE TABLE certificates(sha256 TEXT PRIMARY KEY,visible INTEGER NOT NULL,enabled INTEGER NOT NULL);
                CREATE TABLE assets(name TEXT PRIMARY KEY,extension TEXT NOT NULL,data BLOB NOT NULL);
                INSERT INTO settings VALUES('profile',$settings);
                INSERT INTO assets VALUES('signature-logo','.png',$png);
                INSERT INTO certificates VALUES($hash,0,1);
                PRAGMA user_version=1;
                """;
            command.Parameters.AddWithValue("$settings", JsonSerializer.Serialize(new { HttpPort = 19481, HttpsPort = 0, AllowedOrigins = new[] { "https://custom.invalid" }, PdfSignatureAppearance = new PdfSignatureAppearanceOptions { CustomText = "Migrated style" } }));
            command.Parameters.AddWithValue("$png", png); command.Parameters.AddWithValue("$hash", hash); command.ExecuteNonQuery();
        }
        var migrated = new ProfileDatabase(path, "synthetic-migration");
        var settings = migrated.LoadSettings();
        Check(settings.StartServerOnAppLaunch && settings.HttpPort == 19481 && settings.PdfSignatureAppearance.CustomText == "Migrated style", "v1 migration lost appearance, ports or startup default.");
        Check(File.ReadAllBytes(settings.PdfSignatureAppearance.LogoImagePath!).SequenceEqual(png), "v1 migration lost artwork.");
        Check(settings.AllowedOrigins.Length == 5 && settings.AllowedOrigins.Contains("https://custom.invalid"), "v1 migration did not preserve custom origins and add exact dev/staging sites.");
        Check(!migrated.GetCertificatePreferences().Single().UseForSigning, "Migration enabled a previously hidden certificate.");
        settings.AllowedOrigins = ["https://custom.invalid"]; settings.StartServerOnAppLaunch = false; migrated.SaveServerSettings(settings);
        var reopened = new ProfileDatabase(path, "synthetic-migration").LoadSettings();
        Check(reopened.AllowedOrigins.SequenceEqual(settings.AllowedOrigins) && !reopened.StartServerOnAppLaunch, "Reopening restored origins or startup the user disabled.");
        string jsonPath = Path.Combine(directory, "legacy-settings.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(new { Signing = new ServerOptions { PdfSignatureAppearance = new PdfSignatureAppearanceOptions { CustomText = "JSON imported" } } }));
        var imported = new ProfileDatabase(Path.Combine(directory, "json-import.db"), "synthetic-import");
        imported.ImportLegacySettings(jsonPath);
        Check(imported.GetSignatureProfiles().Single().Appearance.CustomText == "JSON imported", "Initial JSON import lost appearance after constructor migration.");
        string future = Path.Combine(directory, "future.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = future, Pooling = false }.ToString()))
        {
            connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "PRAGMA user_version=4"; command.ExecuteNonQuery();
        }
        try { _ = new ProfileDatabase(future, "synthetic-future"); throw new InvalidOperationException("Future schema was overwritten."); }
        catch (InvalidDataException) { }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
