using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using BetterMoldSign.Server;
using Microsoft.Data.Sqlite;

internal static class ProfileDatabaseChecks
{
    public static void Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "profile-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "profile.db");
            var profile = new ProfileDatabase(path, "synthetic-machine-A");
            var initial = new ServerOptions { NativeApiKey = "synthetic-machine-A-key" };
            profile.SaveSettings(initial);
            var appDraft = profile.LoadSettings();
            appDraft.HttpPort = 29999;
            appDraft.ApplicationTheme = "Dark";
            profile.SaveAppSettings(appDraft);
            var serverDraft = profile.LoadSettings();
            Check(serverDraft.HttpPort == 18480 && serverDraft.ApplicationTheme == "Dark", "App Save leaked server draft values.");
            serverDraft.HttpPort = 19480;
            serverDraft.ApplicationTheme = "Light";
            profile.SaveServerSettings(serverDraft);
            Check(profile.LoadSettings().ApplicationTheme == "Dark", "Server Save overwrote app configuration.");
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Synthetic preference check", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            string hash = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            profile.SetCertificatePreference(hash.ToLowerInvariant(), visible: false, enabled: true);
            var preferences = profile.GetCertificatePreferences();
            Check(preferences.Single().Sha256 == hash && !preferences.Single().Visible, "Certificate preference normalization/persistence failed.");
            using var catalog = new CertificateCatalog(profile.LoadSettings(), new NeverConsent(), profile);
            try { using var ignored = catalog.Open(new CertificateModel { ProviderId = "MSCSP", CertificateBase64 = Convert.ToBase64String(certificate.RawData) }); throw new InvalidOperationException("Hidden certificate reached a signing provider."); }
            catch (CryptographicException error) when (error.Message.Contains("disabled or hidden", StringComparison.Ordinal)) { }
            profile.SetCertificatePreference(hash, visible: true, enabled: false);
            Check(profile.LoadSettings().DisabledCertificateSha256.SequenceEqual(new[] { hash }), "Disabled certificate did not survive profile loading.");
            CheckAtomicPreferences(profile, path, hash);

            string logo = Path.Combine(directory, "signature.png");
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
            File.WriteAllBytes(logo, png);
            var artwork = profile.LoadSettings();
            artwork.PdfSignatureAppearance.LogoImagePath = logo;
            profile.SaveAppSettings(artwork);
            CheckAppearanceProfiles(profile);
            ProfileMigrationChecks.Run(directory, png, hash);
            File.Delete(logo);
            string migrated = Path.Combine(directory, "machine-B");
            Directory.CreateDirectory(migrated);
            string copy = Path.Combine(migrated, "profile.db");
            File.Copy(path, copy);
            var otherMachine = new ProfileDatabase(copy, "synthetic-machine-B");
            var loaded = otherMachine.LoadSettings();
            Check(loaded.ApplicationTheme == "Dark" && loaded.HttpPort == 19480, "Transferring the DB lost shared configuration.");
            Check(loaded.NativeApiKey is null && loaded.TlsCertificatePath is null, "Another machine inherited local credentials or TLS paths.");
            Check(File.ReadAllBytes(loaded.PdfSignatureAppearance.LogoImagePath!).SequenceEqual(png), "Transferring only the DB lost signature artwork.");
            Check(otherMachine.GetSignatureProfiles().Count == 2, "Transferring only the DB lost named signature profiles.");
            Check(otherMachine.GetCertificatePreferences().Single().Enabled == false, "Transferring only the DB lost certificate preferences.");
            File.WriteAllText(loaded.PdfSignatureAppearance.LogoImagePath!, "Changed cache content");
            Check(File.ReadAllBytes(otherMachine.LoadSettings().PdfSignatureAppearance.LogoImagePath!).SequenceEqual(png), "Cached artwork did not recover from the database.");
            try { profile.SetCertificatePreference("bad", true, true); throw new InvalidOperationException("Malformed certificate hash accepted."); }
            catch (ArgumentException) { }
            Console.WriteLine("SQLite profile checks passed: page-scoped saves, certificate blocking, DB-only artwork transfer, and machine-local credential separation.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void CheckAtomicPreferences(ProfileDatabase profile, string path, string hash)
    {
        try
        {
            profile.SetCertificatePreferences([new(hash, false, true), new("bad", true, true)]);
            throw new InvalidOperationException("Malformed preference batch accepted.");
        }
        catch (ArgumentException) { }
        Check(profile.GetCertificatePreferences().Single() == new CertificatePreference(hash, false, false), "Invalid batch changed an earlier certificate permission.");

        string rejectedHash = new('B', 64);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TRIGGER synthetic_failure BEFORE INSERT ON certificates WHEN NEW.sha256='{rejectedHash}' BEGIN SELECT RAISE(ABORT,'Synthetic write failure'); END;";
        command.ExecuteNonQuery();
        try
        {
            profile.SetCertificatePreferences([new(hash, false, true), new(rejectedHash, true, true)]);
            throw new InvalidOperationException("Synthetic database failure was ignored.");
        }
        catch (SqliteException) { }
        Check(profile.GetCertificatePreferences().Single() == new CertificatePreference(hash, false, false), "Database failure committed part of the certificate batch.");
        command.CommandText = "DROP TRIGGER synthetic_failure";
        command.ExecuteNonQuery();
        var committed = new ProfileDatabase(Path.ChangeExtension(path, "batch.db"), "synthetic-batch");
        committed.SetCertificatePreferences([new(hash.ToLowerInvariant(), false, true), new(rejectedHash, true, false)]);
        Check(committed.GetCertificatePreferences().Count == 2 && committed.LoadSettings().HiddenCertificateSha256.ToHashSet().SetEquals([hash, rejectedHash])
            && committed.LoadSettings().DisabledCertificateSha256.ToHashSet().SetEquals([hash, rejectedHash]), "Successful batch lost or mixed certificate permissions.");
    }

    private static void CheckAppearanceProfiles(ProfileDatabase profile)
    {
        string original = profile.GetSignatureProfiles().Single().Id;
        string alternate = profile.SaveSignatureProfile(null, "Alternate", new PdfSignatureAppearanceOptions { CustomText = "Alternate text" });
        Check(profile.LoadSettings().PdfSignatureAppearance.LogoImagePath is not null, "Saving an inactive profile changed default artwork.");
        profile.SetActiveSignatureProfile(alternate);
        profile.SaveApplicationTheme("Light");
        Check(profile.LoadSettings().PdfSignatureAppearance.CustomText == "Alternate text" && profile.LoadSettings().PdfSignatureAppearance.LogoImagePath is null,
            "Theme save replaced the active profile or mixed its artwork.");
        try { profile.SaveSignatureProfile(null, "ALTERNATE", new()); throw new InvalidOperationException("Duplicate profile name accepted."); }
        catch (ArgumentException) { }
        try { profile.SetActiveSignatureProfile("missing"); throw new InvalidOperationException("Missing profile activated."); }
        catch (ArgumentException) { }
        Check(profile.GetSignatureProfiles().Single(value => value.IsActive).Id == alternate, "Failed activation changed the default.");
        profile.DeleteSignatureProfile(alternate);
        Check(profile.GetSignatureProfiles().Single().Id == original && profile.GetSignatureProfiles().Single().IsActive, "Deleting the default did not select a remaining profile.");
        try { profile.DeleteSignatureProfile(original); throw new InvalidOperationException("Last profile deleted."); }
        catch (InvalidOperationException error) when (error.Message.Contains("only remaining", StringComparison.Ordinal)) { }
        profile.SaveSignatureProfile(null, "Alternate", new PdfSignatureAppearanceOptions { CustomText = "Alternate text" });
        profile.SaveApplicationTheme("Dark");
    }

    private sealed class NeverConsent : ISigningConsent
    {
        public bool Confirm(string requester, X509Certificate2 certificate, byte[] data, string operation) => throw new InvalidOperationException("Unexpected key/consent access.");
        public string RequestPin(string tokenLabel) => throw new InvalidOperationException("Unexpected PIN request.");
    }
}
