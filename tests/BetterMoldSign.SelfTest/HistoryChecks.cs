using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using BetterMoldSign.Server;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

internal static class HistoryChecks
{
    public static void Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { CheckDatabase(Path.Combine(directory, "profile.db")); CheckSigning(Path.Combine(directory, "signing.db")); }
        finally { Directory.Delete(directory, recursive: true); }
        Console.WriteLine("Usage history checks passed: v2 migration, bounded metadata, UTC date boundaries, stable paging, consent gating and signing outcomes without document storage.");
    }

    private static void CheckDatabase(string path)
    {
        var database = new ProfileDatabase(path);
        database.SaveApplicationLanguage("ro"); database.SavePreviewInformationLayout("Side");
        string sha = new('A', 64); database.SetCertificatePreference(sha, false, false);
        Sql(path, "DROP TABLE usage_history; PRAGMA user_version=2;");
        database = new ProfileDatabase(path);
        Check(database.LoadSettings().ApplicationLanguage == "ro" && database.LoadSettings().PreviewInformationLayout == "Side"
            && !database.GetCertificatePreferences().Single().UseForSigning, "The v2 migration changed existing preferences.");
        Check(database.GetUsageHistory().Count == 0, "Migration invented prior activity.");
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(2));
        long Add(DateTimeOffset time, string? profile = null) => database.BeginUsage(time, UsageKind.DocumentSigning, "https://msign.gov.md", sha,
            "Synthetic signer", "Synthetic issuer", "STISC USB token", profile);
        _ = Add(start.AddTicks(-1));
        long first = Add(start, "profile'); DROP TABLE usage_history; --");
        database.CompleteUsage(first, UsageResult.Signed);
        Throws<InvalidOperationException>(() => database.CompleteUsage(first, UsageResult.Failed));
        long second = Add(start); long third = Add(start);
        _ = Add(start.AddDays(1));
        var matches = database.GetUsageHistory(start, start.AddDays(1));
        Check(matches.Select(entry => entry.Id).SequenceEqual([third, second, first]), "Date filtering or timestamp tie ordering failed.");
        Check(matches[^1].Result == UsageResult.Signed && matches[^1].ProfileName == "profile'); DROP TABLE usage_history; --", "Terminal status or parameterized metadata changed.");
        var page = database.GetUsageHistory(start, start.AddDays(1), limit: 2);
        _ = Add(start.AddHours(1));
        var older = database.GetUsageHistory(start, start.AddDays(1), page[^1], limit: 2);
        Check(older.Select(entry => entry.Id).SequenceEqual([first]), "New activity shifted the pagination cursor.");
        Throws<ArgumentException>(() => database.GetUsageHistory(start, start));
        Throws<ArgumentOutOfRangeException>(() => database.GetUsageHistory(limit: 201));
        Throws<ArgumentException>(() => database.BeginUsage(start, UsageKind.HashSigning, "Local application", "bad", "", "", "", null));
        _ = database.BeginUsage(start, UsageKind.HashSigning, "Local application", sha, new string('x', 1000), "one\ntwo", "Windows", null);
        var bounded = database.GetUsageHistory(start, start.AddDays(1)).Single(entry => entry.Kind == UsageKind.HashSigning);
        Check(bounded.CertificateName.Length == 512 && bounded.IssuerName == "one two", "Unbounded or multiline metadata reached the list.");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "PRAGMA table_info(usage_history)";
        using var reader = command.ExecuteReader(); var columns = new List<string>();
        while (reader.Read()) { columns.Add(reader.GetString(1)); Check(reader.GetString(2) != "BLOB", "History stores binary contents."); }
        Check(columns.SequenceEqual(["id", "occurred_utc", "kind", "scope", "certificate_sha256", "certificate_name", "issuer_name", "provider_name", "profile_name", "result"]),
            "History contains fields beyond its metadata contract.");
    }

    private static void CheckSigning(string path)
    {
        using var rsa = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Synthetic history signer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var database = new ProfileDatabase(path);
        var history = new SigningUsageHistory(NullLogger<SigningUsageHistory>.Instance, database);
        var consent = new Consent(); var catalog = new Catalog(certificate, database);
        var selection = WindowsCertificates.Describe(certificate, "MSCSP", "synthetic", true, false);
        int signatures = 0;
        byte[] Sign() => ServerEndpoints.SignWithApproval(catalog, consent, selection, "native:DO-NOT-STORE-THIS-CONTROL-HASH", [1, 2, 3],
            "PDF document signing", new PdfSignatureAppearanceOptions(), (_, _) => { signatures++; return [42]; }, history);
        consent.Deny = true;
        Throws<OperationCanceledException>(() => Sign());
        Check(signatures == 0 && database.GetUsageHistory().Count == 0, "Declined consent touched a key or created usage.");
        consent.Deny = false; Check(Sign() is [42], "Signing result changed.");
        var entry = database.GetUsageHistory().Single();
        Check(entry.Result == UsageResult.Signed && entry.Scope == "Local application" && entry.ProfileName == "Synthetic profile", "Approved signing metadata is incomplete or exposes control identity.");
        Throws<CryptographicException>(() => history.Run(certificate, "MSCSP", "https://mpass.gov.md", UsageKind.Authentication, null, () => throw new CryptographicException("synthetic failure")));
        Check(database.GetUsageHistory()[0] is { Kind: UsageKind.Authentication, Result: UsageResult.Failed }, "Failed authentication signature was misreported.");
        Throws<OperationCanceledException>(() => history.Run(certificate, "MSCSP", "https://msign.gov.md", UsageKind.DocumentSigning, null, () => throw new OperationCanceledException()));
        Check(database.GetUsageHistory()[0].Result == UsageResult.Canceled, "Provider cancellation was not recorded.");
        byte[] signed = history.Run(certificate, "MSCSP", "https://msign.gov.md", UsageKind.DocumentSigning, null, () =>
        {
            signatures++; Sql(path, "CREATE TRIGGER reject_completion BEFORE UPDATE ON usage_history BEGIN SELECT RAISE(ABORT,'synthetic write failure'); END;"); return [43];
        });
        Check(signed is [43] && signatures == 2 && database.GetUsageHistory()[0].Result == UsageResult.Started,
            "A completion-write failure changed the signing result or claimed a confirmed outcome.");
        Sql(path, "DROP TRIGGER reject_completion; CREATE TRIGGER reject_start BEFORE INSERT ON usage_history BEGIN SELECT RAISE(ABORT,'synthetic write failure'); END;");
        Throws<SqliteException>(() => Sign());
        Check(signatures == 2, "Signing continued without first recording the approved operation.");
    }

    private sealed class Consent : ISigningConsent
    {
        public bool Deny { get; set; }
        public SigningApproval ApproveSigning(string requester, X509Certificate2 certificate, byte[] data, string operation, bool requiresPin, PdfSignatureAppearanceOptions? defaults)
        {
            if (Deny) throw new OperationCanceledException();
            return new SigningApproval(null, defaults?.Copy()) { AppearanceProfileName = "Synthetic profile" };
        }
    }
    private sealed class Catalog(X509Certificate2 certificate, ProfileDatabase database) : ICertificateCatalog
    {
        public List<CertificateModel> Enumerate(bool privateOnly, bool validated, CancellationToken cancellationToken = default) => [];
        public SigningIdentity Open(CertificateModel selection)
        {
            Check(database.GetUsageHistory()[0].Result == UsageResult.Started, "Key opened before a durable usage record.");
            return new SigningIdentity(X509CertificateLoader.LoadCertificate(certificate.RawData));
        }
    }
    private static void Sql(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open(); using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
    }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); throw new InvalidOperationException("Expected " + typeof(T).Name); } catch (T) { }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
