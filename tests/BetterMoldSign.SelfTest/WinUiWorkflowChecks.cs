using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BetterMoldSign.Core;
using BetterMoldSign.WinUI;

internal static class WinUiWorkflowChecks
{
    public static async Task Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "winui-workflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = new ProfileDatabase(Path.Combine(directory, "profile.db"));
        database.SaveSettings(new ServerOptions { HttpPort = 19480, HttpsPort = 0, NativeApiKey = "synthetic-winui-key", StartServerOnAppLaunch = false });
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Synthetic Signer,O=Test Issuer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var model = WindowsCertificates.Describe(certificate, "MSCSP", "provider-specific-id", true, false);
        await File.WriteAllTextAsync(Path.Combine(directory, "synthetic-certificates.json"), JsonSerializer.Serialize(new CertificateDiscoveryResult([model], "X64", 0, []), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var item = new CertificateItem(model, certificate.GetCertHashString(HashAlgorithmName.SHA256), true, true);
        Check(item.HeaderName == "Synthetic Signer" && item.HeaderIssuer.Length == 0 && item.HeaderProvider == "Windows",
            "self-signed headers do not repeat the subject as issuer and retain the Windows source label");
        Check(item.MatchesSearch("signer") && item.MatchesSearch("test issuer"), "one search matches name and issuer");
        Check(item.MatchesSearch(string.Join(":", item.Sha1.Chunk(2).Select(chars => new string(chars)))) && item.MatchesSearch(item.Sha256.ToLowerInvariant()), "search normalizes SHA fingerprints");
        Check(!item.MatchesSearch("not present") && !item.MatchesSearch(":::"), "unmatched or empty normalized fingerprint does not match every row");
        var disabled = new CertificateItem(model, item.Sha256, false, true);
        Check(!disabled.UseForSigning, "legacy hidden certificates remain disabled");
        disabled.UseForSigning = true;
        Check(disabled.Visible && disabled.Enabled, "one switch enables both legacy gates");

        byte[] signed = DocumentTemplate.CreateLoremPdf();
        var handler = new FakeServer(model, signed);
        using var viewModel = new MainViewModel(Path.Combine(directory, "profile.db"), handler);
        await viewModel.InitializeAsync();
        Check(viewModel.IsRunning && viewModel.SigningCertificates.Count == 1, "controller attaches to authenticated host");
        viewModel.ThemePreference = "Light";
        Check(database.LoadSettings().ApplicationTheme == "Light", "selected theme must persist before the signing server reads it");
        viewModel.ThemePreference = "Dark";
        Check(database.LoadSettings().ApplicationTheme == "Dark", "theme switches must persist without a separate Save action");
        await viewModel.ChangeTokenPinWithMiddlewareAsync(item);
        Check(viewModel.Error.Length == 0 && handler.PinChangeRequests == 1, "native PIN action sends public identity without paths or PINs");
        Check(viewModel.AppearanceProfiles.Count >= 1, "legacy appearance migrated to default profile");
        int initialProfiles = viewModel.AppearanceProfiles.Count;
        viewModel.NewSignatureProfile(); viewModel.AppearanceProfileName = "Second style"; viewModel.CustomText = "Second style text";
        await viewModel.SaveSignatureAsync();
        Check(viewModel.Error.Length == 0 && viewModel.AppearanceProfiles.Count == initialProfiles + 1 && database.GetSignatureProfiles().Single(value => value.IsActive).Name != "Second style", "saving a profile does not change the default");
        viewModel.CustomText = "Unsaved draft";
        await viewModel.SetDefaultSignatureProfileAsync();
        Check(viewModel.Error.Length == 0 && database.GetSignatureProfiles().Single(value => value.IsActive).Name == "Second style"
            && database.LoadSettings().PdfSignatureAppearance.CustomText == "Second style text", "default selection uses saved appearance without silently saving a draft");
        viewModel.SelectedAppearanceProfile = viewModel.AppearanceProfiles.First(value => value.Name != "Second style");
        Check(viewModel.CustomText != "Second style text", "selecting a profile reloads appearance draft");

        string source = Path.Combine(directory, "source.pdf");
        await File.WriteAllBytesAsync(source, DocumentTemplate.CreateLoremPdf());
        await viewModel.LoadDocumentAsync(source);
        await viewModel.SignAsync();
        Check(viewModel.Error.Length == 0 && viewModel.HasSignedDocument && handler.SignRequests == 1, "signing completes before a destination is chosen");
        var update = await viewModel.PrepareForUpdateAsync();
        Check(!update.Ready && viewModel.Error.Contains("Save", StringComparison.Ordinal) && viewModel.HasUnsavedSignedDocument,
            "an update could discard an unsaved signed document");
        Check(Directory.GetFiles(directory, "*.pdf").Length == 1, "signing does not write an output automatically");
        await viewModel.SaveSignedDocumentAsync(source);
        Check(viewModel.Error.Length > 0 && viewModel.HasSignedDocument, "saving over selected input is rejected and signed result retained");
        string target = Path.Combine(directory, "saved.pdf");
        await viewModel.SaveSignedDocumentAsync(target);
        Check(viewModel.Error.Length == 0 && (await File.ReadAllBytesAsync(target)).SequenceEqual(signed), "completed signature can be saved without signing again");
        Check(!viewModel.HasUnsavedSignedDocument, "saving did not clear the unsaved-update guard");
        await viewModel.RefreshAsync(liveOnly: true);
        Check(handler.PassiveRequests == 1, "background refresh uses passive endpoint");
        viewModel.Certificates[0].UseForSigning = false;
        await viewModel.SaveCertificatesAsync();
        Check(viewModel.SigningCertificates.Count == 0 && viewModel.SelectedCertificate is null, "disabled certificate vanishes and selection clears");
        var savedPreference = database.GetCertificatePreferences().Single();
        Check(!savedPreference.Visible && !savedPreference.Enabled, "one permission persists both gates");
        await viewModel.LoadDocumentAsync(source);
        Check(!viewModel.HasSignedDocument, "changing input discards stale signed result");
        Console.WriteLine("WinUI headless workflow checks passed.");
    }

    private sealed class FakeServer(CertificateModel model, byte[] signed) : HttpMessageHandler
    {
        public int SignRequests { get; private set; }
        public int PassiveRequests { get; private set; }
        public int PinChangeRequests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.Headers.Authorization?.Parameter == "synthetic-winui-key" && !request.Headers.Contains("Origin"), "native calls use controller bearer, no web origin");
            string path = request.RequestUri!.AbsolutePath;
            object body = path switch
            {
                "/v1/host/status" => new { status = "running" },
                "/v1/host/certificates" => new CertificateDiscoveryResult([model], "X64", 0, []),
                "/v1/host/cards" => new SmartCardDiscoveryResult([], []),
                "/sign/data" => new { },
                "/v1/host/token/change-pin-middleware" => new { },
                _ when path.StartsWith("/sign/data/PKCS11/", StringComparison.Ordinal) => new { base64File = Convert.ToBase64String(signed) },
                _ => throw new InvalidOperationException("Unexpected synthetic HTTP call: " + path)
            };
            if (request.RequestUri.Query.Contains("passive=true", StringComparison.Ordinal)) PassiveRequests++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
            if (path == "/v1/host/token/change-pin-middleware")
            {
                using var input = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Check(input.RootElement.GetProperty("certificateBase64").GetString() == model.CertificateBase64,
                    "PIN action carries the selected public DER");
                Check(!input.RootElement.TryGetProperty("modulePath", out _) && !input.RootElement.TryGetProperty("pin", out _)
                    && !input.RootElement.TryGetProperty("currentPin", out _) && !input.RootElement.TryGetProperty("newPin", out _),
                    "PIN action never transmits a path or credential");
                PinChangeRequests++;
                response.StatusCode = HttpStatusCode.NoContent;
            }
            if (path == "/sign/data")
            {
                using var input = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Check(input.RootElement.GetProperty("algorithm").GetString() == "SHA-256"
                    && input.RootElement.GetProperty("signFormat").GetString() == "PAdES-T", "native workflow requests SHA-256 and a timestamp without format downgrade");
                Check(input.RootElement.GetProperty("certificate").GetProperty("certificateBase64").GetString() == model.CertificateBase64,
                    "signing request carries selected certificate DER");
                Check(input.RootElement.TryGetProperty("pdfAppearance", out _), "selected appearance goes to local approval");
                SignRequests++;
                response.StatusCode = HttpStatusCode.Created;
                response.Headers.Location = new Uri("/sign/data/PKCS11/synthetic/PAdES", UriKind.Relative);
            }
            return response;
        }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("WinUI workflow: " + message); }
}
