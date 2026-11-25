using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using BetterMoldSign.WinUI;
using Microsoft.Data.Sqlite;

internal static class CertificateAutosaveChecks
{
    public static async Task Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "certificate-autosave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "profile.db");
        var database = new ProfileDatabase(path);
        database.SaveSettings(new ServerOptions { HttpPort = 19480, HttpsPort = 0, NativeApiKey = "synthetic-certificate-key", StartServerOnAppLaunch = false });
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Synthetic autosave signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var windows = WindowsCertificates.Describe(certificate, "MSCSP", "synthetic-id", true, false);
        var token = windows with { ProviderId = "PCSC:EPASS2003:synthetic-token" };
        using var model = new MainViewModel(path, new Host([windows, token]));
        await model.InitializeAsync();
        Check(model.Certificates.Count == 2 && model.SigningCertificates.Count == 2, "synthetic duplicate inventory missing");

        await model.SetCertificateUseAsync(model.Certificates[0], false);
        Check(model.Error.Length == 0 && model.Certificates.All(item => !item.UseForSigning), "change did not synchronize duplicate providers");
        Check(model.SigningCertificates.Count == 0 && model.SelectedCertificate is null, "disabled certificate remained selectable");
        var reopened = new ProfileDatabase(path);
        Check(reopened.GetCertificatePreferences().Single() is { Visible: false, Enabled: false }, "change was not persisted immediately");

        await model.SetCertificateUseAsync(model.Certificates[1], true);
        Check(model.Certificates.All(item => item.UseForSigning) && model.SigningCertificates.Count == 2, "enabling did not restore signing entries");
        Check(model.SelectedCertificate is null, "enabling silently selected a signing identity");
        model.SelectedCertificate = model.SigningCertificates[1];
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER reject_certificate_update BEFORE UPDATE ON certificates BEGIN SELECT RAISE(ABORT, 'synthetic write failure'); END";
            command.ExecuteNonQuery();
        }
        await model.SetCertificateUseAsync(model.Certificates[0], false);
        Check(model.Error.Length != 0 && model.Certificates.All(item => item.UseForSigning), "failed write changed displayed permissions");
        Check(model.SigningCertificates.Count == 2 && model.SelectedCertificate == model.Certificates[1], "failed write changed signing identity");
        Check(reopened.GetCertificatePreferences().Single() is { Visible: true, Enabled: true }, "failed write altered stored preference");
        CheckCoordinatedDeletion(Path.Combine(directory, "coordinated-deletion.db"));
        await CheckDeletionAsync(Path.Combine(directory, "deletion.db"), certificate);
        Console.WriteLine("Certificate autosave checks passed with synthetic certificates and a simulated host.");
    }

    private static void CheckCoordinatedDeletion(string path)
    {
        var database = new ProfileDatabase(path);
        string selected = new('B', 64), other = new('C', 64);
        database.SetCertificatePreference(selected, false, false);
        database.SetCertificatePreference(other, true, true);
        int callbacks = 0;
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER reject_certificate_delete BEFORE DELETE ON certificates BEGIN SELECT RAISE(ABORT, 'synthetic delete failure'); END";
            command.ExecuteNonQuery();
            Reject<SqliteException>(() => database.RemoveCertificatePreferenceAfter(selected, () => callbacks++));
            Check(callbacks == 0 && database.GetCertificatePreferences().Count == 2, "database failure invoked Windows removal or changed preferences");
            command.CommandText = "DROP TRIGGER reject_certificate_delete"; command.ExecuteNonQuery();
        }
        Reject<OperationCanceledException>(() => database.RemoveCertificatePreferenceAfter(selected, () => { callbacks++; throw new OperationCanceledException(); }));
        Check(callbacks == 1 && database.GetCertificatePreferences().Count == 2, "canceled callback did not roll back preference deletion");
        Reject<IOException>(() => database.RemoveCertificatePreferenceAfter(selected, () => { callbacks++; throw new IOException("Synthetic Windows removal failure"); }));
        Check(callbacks == 2 && database.GetCertificatePreferences().Count == 2, "failed callback did not roll back preference deletion");
        database.RemoveCertificatePreferenceAfter(selected.ToLowerInvariant(), () => callbacks++);
        Check(callbacks == 3 && database.GetCertificatePreferences().Single() == new CertificatePreference(other, true, true), "successful callback did not commit only the selected preference deletion");
    }

    private static async Task CheckDeletionAsync(string path, X509Certificate2 certificate)
    {
        var database = new ProfileDatabase(path);
        database.SaveSettings(new ServerOptions { HttpPort = 19480, HttpsPort = 0, NativeApiKey = "synthetic-certificate-key", StartServerOnAppLaunch = false });
        string hash = certificate.GetCertHashString(HashAlgorithmName.SHA256), other = new('A', 64);
        database.SetCertificatePreference(hash, false, false);
        database.SetCertificatePreference(other, false, false);
        database.RemoveCertificatePreference(hash.ToLowerInvariant());
        database.RemoveCertificatePreference(hash);
        Check(database.GetCertificatePreferences().Single() == new CertificatePreference(other, false, false), "normalized or repeated deletion changed another preference");
        try { database.RemoveCertificatePreference("invalid"); throw new InvalidOperationException("invalid certificate deletion accepted"); }
        catch (ArgumentException) { }
        database.SetCertificatePreference(hash, false, false);
        var selected = WindowsCertificates.Describe(certificate, "MSCSP", hash, true, false);
        using var host = new DeletionHost(selected);
        using var model = new MainViewModel(path, host);
        await model.InitializeAsync();
        var item = model.Certificates.Single();
        host.Cancel = true;
        await model.DeleteCertificateAsync(item);
        Check(model.Error.Length != 0 && database.GetCertificatePreferences().Count == 2, "canceled Windows deletion removed preferences");
        host.Cancel = false; host.Result = HttpStatusCode.InternalServerError;
        await model.DeleteCertificateAsync(item);
        Check(model.Error.Length != 0 && database.GetCertificatePreferences().Count == 2, "failed Windows deletion removed preferences");
        Check(model.Certificates.Single() == item && !item.UseForSigning, "failed deletion changed displayed certificate state");
        host.Result = HttpStatusCode.NoContent;
        await model.DeleteCertificateAsync(item);
        Check(model.Error.Length == 0 && model.Certificates.Count == 0 && host.DeleteRequests == 3, "successful Windows deletion did not refresh inventory");
        Check(database.GetCertificatePreferences().Single() == new CertificatePreference(other, false, false), "successful Windows deletion did not remove only its saved preference");
    }

    private sealed class DeletionHost(CertificateModel certificate) : HttpMessageHandler
    {
        public bool Cancel { get; set; }
        public HttpStatusCode Result { get; set; } = HttpStatusCode.NoContent;
        public int DeleteRequests { get; private set; }
        private bool deleted;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/host/certificates/delete")
            {
                Check(request.Method == HttpMethod.Post && request.Headers.Authorization?.Parameter == "synthetic-certificate-key", "deletion did not use authenticated native endpoint");
                DeleteRequests++;
                if (Cancel) throw new OperationCanceledException("Synthetic user cancellation");
                deleted = Result == HttpStatusCode.NoContent;
                return Task.FromResult(new HttpResponseMessage(Result) { Content = JsonContent.Create(new { error = "Synthetic removal result" }) });
            }
            Check(request.Method == HttpMethod.Get, "unexpected deletion-test mutation");
            object response = path switch
            {
                "/v1/host/status" => new { status = "running" },
                "/v1/host/certificates" => new CertificateDiscoveryResult(deleted ? [] : [certificate], "X64", 0, []),
                "/v1/host/cards" => new SmartCardDiscoveryResult([], []),
                _ => throw new InvalidOperationException("Unexpected synthetic deletion host call")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }

    private sealed class Host(CertificateModel[] certificates) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Check(request.Method == HttpMethod.Get, "autosave sent a token or server mutation");
            object response = request.RequestUri!.AbsolutePath switch
            {
                "/v1/host/status" => new { status = "running" },
                "/v1/host/certificates" => new CertificateDiscoveryResult([.. certificates], "X64", 0, []),
                "/v1/host/cards" => new SmartCardDiscoveryResult([], []),
                _ => throw new InvalidOperationException("Unexpected synthetic host call")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException("Certificate autosave: " + message);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Certificate autosave: expected " + typeof(T).Name);
    }
}
