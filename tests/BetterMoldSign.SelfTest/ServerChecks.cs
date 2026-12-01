using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using BetterMoldSign.Core;
using BetterMoldSign.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

internal static class ServerChecks
{
    private const string Origin = "https://msign.gov.md";
    private const string ApiKey = "synthetic-http-test-key";

    public static async Task Run()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Synthetic HTTP Test,SERIALNUMBER=0000000000000", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var consent = new TestConsent();
        var catalog = new TestCatalog(certificate, rsa);
        string profileDirectory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "host-profile-" + Guid.NewGuid().ToString("N"));
        var profile = new ProfileDatabase(Path.Combine(profileDirectory, "profile.db"), "synthetic-host");
        profile.SaveSettings(new ServerOptions());
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        await using var app = ServerApplication.Build([
            $"--Signing:HttpPort={port}", "--Signing:HttpsPort=0", "--Signing:TimestampUrl=", $"--Signing:NativeApiKey={ApiKey}"
        ], builder =>
        {
            builder.Logging.ClearProviders();
            var serverOptions = (ServerOptions)builder.Services.Single(value => value.ServiceType == typeof(ServerOptions)).ImplementationInstance!;
            serverOptions.AllowedOrigins = [.. serverOptions.AllowedOrigins, "https://custom.invalid"];
            builder.Services.RemoveAll<ICertificateCatalog>();
            builder.Services.RemoveAll<ISigningConsent>();
            builder.Services.AddSingleton<ICertificateCatalog>(catalog);
            builder.Services.AddSingleton<ISigningConsent>(consent);
            builder.Services.AddSingleton(profile);
            builder.Services.AddHttpClient("timestamp").ConfigurePrimaryHttpMessageHandler(() => new NoNetworkHandler());
        });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10)
            };
            async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? body = null,
                string? origin = Origin, string? bearer = null, string? host = null, string? accept = null, string? desktop = null)
            {
                using var message = new HttpRequestMessage(method, path) { Content = body };
                if (origin is not null) message.Headers.Add("Origin", origin);
                if (bearer is not null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                if (host is not null) message.Headers.Host = host;
                if (accept is not null) message.Headers.Accept.ParseAdd(accept);
                if (desktop is not null) message.Headers.Add("moldSign", desktop);
                return await http.SendAsync(message);
            }
            async Task Expect(HttpMethod method, string path, int expected, HttpContent? body = null,
                string? origin = Origin, string? bearer = null, string? host = null, string? desktop = null)
            {
                using var response = await Send(method, path, body, origin, bearer, host, desktop: desktop);
                Check((int)response.StatusCode == expected, $"{method} {path}: expected {expected}, got {(int)response.StatusCode}");
            }
            static HttpContent Json(object value) => JsonContent.Create(value, options: LegacyWire.Json);
            async Task<string> Submit(string path, HttpContent body, string? origin = Origin, string? bearer = null)
            {
                using var response = await Send(HttpMethod.Post, path, body, origin, bearer);
                Check(response.StatusCode == HttpStatusCode.Created, "signing request accepted");
                Check(response.Headers.Location is not null && response.Headers.Contains("sessionId"), "legacy Location and session header");
                return response.Headers.Location!.AbsoluteUri;
            }
            byte[] data = Encoding.UTF8.GetBytes("Synthetic HTTP document șț <tag> & value");
            SignDataInput Document(string format = "XAdES-BES") => new()
            {
                Data = Convert.ToBase64String(data), Algorithm = "SHA-256", SignatureType = "Embedded",
                SignFormat = format, ContentType = "Binary", Certificate = catalog.Model
            };
            await Expect(HttpMethod.Post, "/sign/data", 400, Json(Document("PAdES-T") with { SelectCertificateInReview = true }));
            await Expect(HttpMethod.Post, "/sign/data", 400, Json(Document("PAdES-T") with { SelectCertificateInReview = true }), bearer: ApiKey);
            await Expect(HttpMethod.Post, "/sign/data", 400, Json(Document() with { SelectCertificateInReview = true }), origin: null, bearer: ApiKey);

            using (var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            using (var ecCertificate = new CertificateRequest("CN=Synthetic EC,SERIALNUMBER=0000000000001", ec, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1)))
            using (var noIdentity = new CertificateRequest("CN=Synthetic without identity", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1)))
            {
                var ecModel = WindowsCertificates.Describe(ecCertificate, "TEST-EC", "ec", true, false);
                var noIdentityModel = WindowsCertificates.Describe(noIdentity, "TEST-NO-ID", "rsa-no-id", true, false);
                catalog.ExtraCertificates = [ecModel, noIdentityModel];
                using var mpassDiscovery = await Send(HttpMethod.Get, "/certificates", origin: "https://mpass.gov.md");
                using var msignDiscovery = await Send(HttpMethod.Get, "/certificates");
                using var mpassJson = JsonDocument.Parse(await mpassDiscovery.Content.ReadAsStringAsync());
                using var msignJson = JsonDocument.Parse(await msignDiscovery.Content.ReadAsStringAsync());
                Check(mpassJson.RootElement.GetProperty("certificateModel").GetArrayLength() == 1, "MPass picker excludes EC and absent identity");
                Check(msignJson.RootElement.GetProperty("certificateModel").GetArrayLength() == 3, "MSign discovery preserves PDF-capable EC and other signing certificates");
                int openedBeforeUnsupported = catalog.OpenCount;
                int consentBeforeUnsupported = consent.ConfirmCount;
                await Expect(HttpMethod.Post, "/sign/data", 501, Json(Document() with { Certificate = ecModel }));
                await Expect(HttpMethod.Post, "/sign/data", 501, Json(Document() with { Certificate = noIdentityModel }), origin: "https://mpass.gov.md");
                Check(catalog.OpenCount == openedBeforeUnsupported && consent.ConfirmCount == consentBeforeUnsupported, "unsupported XAdES/auth certificate rejected before consent and provider access");
                catalog.ExtraCertificates = [];
            }

            using (var response = await Send(HttpMethod.Get, "/certificates"))
            {
                var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var item = json.RootElement.GetProperty("certificateModel")[0];
                Check(item.GetProperty("privateKeyPresent").GetBoolean(), "certificate JSON boolean");
                Check(item.GetProperty("certificateBase64").GetString() == catalog.Model.CertificateBase64, "certificate DER exposed unchanged");
                Check(response.Headers.CacheControl?.NoStore == true, "certificate response not cached");
            }
            using (var response = await Send(HttpMethod.Get, "/certificates", accept: "application/xml"))
            {
                var xml = XDocument.Parse(await response.Content.ReadAsStringAsync());
                Check(xml.Root!.Name.LocalName == "CertificateListModel", "legacy certificate XML root");
                Check(xml.Descendants("privateKeyPresent").Single().Value == "true" && xml.Descendants("authority").Single().Value == "false", "XML booleans use lowercase lexical values");
            }
            await Expect(HttpMethod.Get, "/certificates", 401, origin: null);
            await Expect(HttpMethod.Get, "/certificates", 401, origin: "https://evil.invalid");
            foreach (string portal in new[] { "https://mpass.dev.egov.md", "https://mpass.staging.egov.md", "https://msign.dev.egov.md", "https://msign.staging.egov.md" })
            {
                await Expect(HttpMethod.Get, "/certificates", 200, origin: portal);
                var legacy = Document() with { Algorithm = "SHA-1" };
                string session = await Submit("/sign/data", Json(legacy), origin: portal);
                using var signedLegacy = await Send(HttpMethod.Get, session, origin: portal);
                Check(signedLegacy.IsSuccessStatusCode, "explicit dev/staging portal can retrieve its consented legacy SHA-1 signature");
                var raw = new { algorithm = "SHA-1", digest = Convert.ToBase64String(SHA1.HashData(data)), certificate = catalog.Model };
                await Expect(HttpMethod.Post, "/v1/sign/hash", 400, Json(raw), origin: portal);
            }
            await Expect(HttpMethod.Get, "/certificates", 401, origin: "https://mpass.dev.egov.md.attacker.invalid");
            await Expect(HttpMethod.Get, "/certificates", 401, origin: "https://other.staging.egov.md");
            await Expect(HttpMethod.Get, "/certificates", 401, origin: "http://mpass.dev.egov.md");
            await Expect(HttpMethod.Get, "/certificates", 401, origin: "https://mpass.dev.egov.md:444");
            await Expect(HttpMethod.Get, "/certificates", 200, origin: "https://custom.invalid");
            await Expect(HttpMethod.Post, "/sign/data", 400, Json(Document() with { Algorithm = "SHA-1" }), origin: "https://custom.invalid");
            await Expect(HttpMethod.Get, "/certificates", 403, host: "rebound.attacker.invalid");
            await Expect(HttpMethod.Get, "/certificates", 200, origin: null, bearer: ApiKey);
            await Expect(HttpMethod.Get, "/certificates", 401, origin: null, bearer: "wrong");
            await Expect(HttpMethod.Get, "/certificates", 401, origin: null, desktop: "DesktopSuiteClient");
            await Expect(HttpMethod.Get, "/v1/host/status", 401);
            await Expect(HttpMethod.Get, "/v1/host/status", 401, origin: null, bearer: "wrong");
            await Expect(HttpMethod.Get, "/v1/host/status", 200, origin: null, bearer: ApiKey);
            await Expect(HttpMethod.Get, "/v1/host/certificates", 401);
            await Expect(HttpMethod.Get, "/v1/host/certificates", 401, origin: null, bearer: "wrong");
            await Expect(HttpMethod.Get, "/v1/host/certificates", 200, origin: null, bearer: ApiKey);
            await Expect(HttpMethod.Get, "/v1/host/cards", 401);
            await Expect(HttpMethod.Get, "/v1/host/cards", 401, origin: null, bearer: "wrong");
            await Expect(HttpMethod.Post, "/v1/host/certificates/delete", 401, Json(catalog.Model));
            await Expect(HttpMethod.Post, "/v1/host/token/change-pin", 401, Json(catalog.Model));
            await Expect(HttpMethod.Post, "/v1/host/certificates/delete", 401, Json(catalog.Model), bearer: ApiKey);
            await Expect(HttpMethod.Post, "/v1/host/token/change-pin", 401, Json(catalog.Model), bearer: ApiKey);
            await Expect(HttpMethod.Post, "/v1/host/certificates/delete", 401, Json(catalog.Model), origin: null, bearer: "wrong");
            await Expect(HttpMethod.Post, "/v1/host/token/change-pin", 401, Json(catalog.Model), origin: null, bearer: "wrong");
            await Expect(HttpMethod.Post, "/v1/host/token/change-pin-middleware", 401, Json(catalog.Model));
            await Expect(HttpMethod.Post, "/v1/host/token/change-pin-middleware", 401, Json(catalog.Model), bearer: ApiKey);
            await Expect(HttpMethod.Post, "/v1/host/token/change-pin-middleware", 401, Json(catalog.Model), origin: null, bearer: "wrong");
            await Expect(HttpMethod.Post, "/v1/host/token/change-pin-middleware", 501, Json(catalog.Model), origin: null, bearer: ApiKey);
            using (var rejectedPinChange = await Send(HttpMethod.Post, "/v1/host/token/change-pin-middleware",
                Json(catalog.Model with { ProviderId = Epass2003Certificates.ProviderPrefix + "not-live" }), origin: null, bearer: ApiKey))
                Check(!rejectedPinChange.IsSuccessStatusCode, "A forged independent provider cannot reach PIN maintenance.");
            await Expect(HttpMethod.Post, "/v1/host/stop", 401);
            await Expect(HttpMethod.Post, "/v1/host/stop", 401, origin: null, bearer: "wrong");
            Check(!app.Lifetime.ApplicationStopping.IsCancellationRequested, "browser origins and wrong native keys cannot stop the server");
            var signingSessions = app.Services.GetRequiredService<SigningSessions>();
            using (var releaseSigning = new ManualResetEventSlim())
            {
                var signingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                string pending = signingSessions.Submit("synthetic-owner", "synthetic", () =>
                {
                    signingStarted.TrySetResult();
                    if (!releaseSigning.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Synthetic signing barrier timed out.");
                    return [42];
                });
                try
                {
                    await signingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Expect(HttpMethod.Post, "/v1/host/stop", 409, origin: null, bearer: ApiKey);
                    Check(!app.Lifetime.ApplicationStopping.IsCancellationRequested, "pending signing prevents shutdown and provider disposal");
                }
                finally { releaseSigning.Set(); }
                _ = await signingSessions.Get("synthetic-owner", "synthetic", pending, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
            using (var response = await Send(HttpMethod.Get, "/v1/certificates", origin: null, bearer: ApiKey))
            {
                Check(response.IsSuccessStatusCode, "native certificate discovery accepted");
                var discovery = JsonSerializer.Deserialize<CertificateDiscoveryResult>(await response.Content.ReadAsStringAsync(), LegacyWire.Json)!;
                Check(discovery.Certificates.Single().CertificateBase64 == catalog.Model.CertificateBase64, "shared discovery payload retains certificate identity");
                Check(discovery.ConfiguredPkcs11Modules == 0 && !string.IsNullOrWhiteSpace(discovery.ProcessArchitecture), "discovery exposes process architecture and configured module count");
                Check(discovery.DiscoveryErrors.SequenceEqual(catalog.DiscoveryErrors), "discovery includes redacted provider diagnostics");
                Check(catalog.LastDiscoveryCanBeCanceled, "HTTP discovery passes request cancellation to its provider catalog");
            }
            await Expect(HttpMethod.Post, "/sign/data", 400, new StringContent("{", Encoding.UTF8, "application/json"));
            await Expect(HttpMethod.Post, "/sign/data", 415, new StringContent("data", Encoding.UTF8, "text/plain"));
            string deep = string.Concat(Enumerable.Repeat("<field>", 80)) + "x" + string.Concat(Enumerable.Repeat("</field>", 80));
            await Expect(HttpMethod.Post, "/sign/data", 400, new StringContent(deep, Encoding.UTF8, "application/xml"));
            await Expect(HttpMethod.Post, "/sign/data", 400, new StringContent("<!DOCTYPE root [<!ENTITY value 'x'>]><root><data>&value;</data></root>", Encoding.UTF8, "application/xml"));
            await Expect(HttpMethod.Post, "/sign/data", 501, Json(Document("XAdES-T")));
            await Expect(HttpMethod.Post, "/sign/data", 400, Json(Document("XAdES-BES") with { PdfAppearance = new() }));

            var xmlRequest = new XElement("SignDataInputModel",
                new XElement("data", Convert.ToBase64String(data)), new XElement("algorithm", "SHA-256"),
                new XElement("signFormat", "XAdES-BES"), new XElement("signatureType", "Embedded"),
                new XElement("contentType", "Binary"), new XElement("certificate",
                    new XElement("certificateId", catalog.Model.CertificateId), new XElement("providerId", "TEST"),
                    new XElement("certificateBase64", catalog.Model.CertificateBase64),
                    new XElement("authority", false), new XElement("trusted", true),
                    new XElement("privateKeyPresent", true), new XElement("verified", 0)));
            string signedLocation = await Submit("/sign/data", new StringContent(xmlRequest.ToString(), Encoding.UTF8, "application/xml"));
            using (var response = await Send(HttpMethod.Get, signedLocation, accept: "application/xml"))
            {
                Check(response.StatusCode == HttpStatusCode.OK, "XML signing result returned");
                var result = XDocument.Parse(await response.Content.ReadAsStringAsync());
                var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
                document.LoadXml(Encoding.UTF8.GetString(Convert.FromBase64String(result.Root!.Element("base64File")!.Value)));
                var verifier = new SignedXml(document);
                verifier.LoadXml(document.DocumentElement!);
                Check(verifier.CheckSignature(certificate, verifySignatureOnly: true), "HTTP XML request generated valid XAdES signature");
            }
            await Expect(HttpMethod.Get, signedLocation, 404);

            byte[] digest = SHA256.HashData(data);
            var hashInput = new SignHashInput { Certificate = catalog.Model, Algorithm = "SHA256withRSA", Digest = Convert.ToBase64String(digest) };
            string hashLocation = await Submit("/v1/sign/hash", Json(hashInput));
            using (var response = await Send(HttpMethod.Get, hashLocation, origin: "https://mpass.gov.md"))
                Check(response.StatusCode == HttpStatusCode.NotFound, "result bound to requesting origin");
            using (var response = await Send(HttpMethod.Get, hashLocation))
            {
                Check(response.StatusCode == HttpStatusCode.OK, "hash signature returned");
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                byte[] signature = Convert.FromBase64String(json.RootElement.GetProperty("signature").GetString()!);
                Check(rsa.VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "raw digest signed without double hashing");
                Check(!rsa.VerifyHash(SHA256.HashData(digest), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "double-hashed digest does not verify");
            }
            int opened = catalog.OpenCount;
            consent.Allow = false;
            string denied = await Submit("/v1/sign/hash", Json(hashInput));
            await Expect(HttpMethod.Get, denied, 400);
            Check(catalog.OpenCount == opened, "denied consent never opens private key");
            consent.Allow = true;
            Check(consent.ConfirmCount == 7 && consent.PinCount == 0, "only requested synthetic operations prompted; no PIN access");
            catalog.NextOpenError = new Epass2003PinException(0x63C1);
            string failedPin = await Submit("/v1/sign/hash", Json(hashInput));
            using (var response = await Send(HttpMethod.Get, failedPin))
            {
                Check(response.StatusCode == HttpStatusCode.BadRequest && (await response.Content.ReadAsStringAsync()).Contains("1 attempt(s) remaining", StringComparison.Ordinal), "Authenticated PIN status was lost or leaked an unsafe provider message.");
            }
            consent.PdfAppearanceOverride = new PdfSignatureAppearanceOptions { Width = double.NaN };
            var changedAppearance = profile.LoadSettings();
            changedAppearance.PdfSignatureAppearance.CustomText = "Saved after host startup";
            profile.SaveAppSettings(changedAppearance);
            int openedBeforeInvalidAppearance = catalog.OpenCount;
            string invalidAppearance = await Submit("/v1/sign/pdf", Json(Document("PDF-CMS")));
            await Expect(HttpMethod.Get, invalidAppearance, 400);
            Check(catalog.OpenCount == openedBeforeInvalidAppearance, "invalid approved PDF appearance fails before private-key access");
            Check(consent.LastPdfDefaults?.CustomText == "Saved after host startup", "running host uses newly saved appearance without restart");
            consent.PdfAppearanceOverride = null;
            consent.Allow = false;
            app.Services.GetRequiredService<ServerOptions>().TimestampUrl = "https://synthetic-timestamp.invalid/";
            int beforeNativeAppearance = catalog.OpenCount;
            string nativeAppearance = await Submit("/sign/data", Json(Document("PAdES-T") with
            {
                PdfAppearance = new PdfSignatureAppearanceOptions { CustomText = "This document only" }
            }), origin: null, bearer: ApiKey);
            await Expect(HttpMethod.Get, nativeAppearance, 400, origin: null, bearer: ApiKey);
            Check(consent.LastPdfDefaults?.CustomText == "This document only" && catalog.OpenCount == beforeNativeAppearance,
                "native per-document appearance is shown for approval before key access");
            consent.Allow = true;
            using (var authentication = await Send(HttpMethod.Post, "/sign/data", Json(Document()), origin: "https://mpass.gov.md"))
            {
                Check(authentication.StatusCode == HttpStatusCode.Created, "Synthetic MPass signature was not accepted.");
                using var result = await Send(HttpMethod.Get, authentication.Headers.Location!.AbsoluteUri, origin: "https://mpass.gov.md");
                Check(result.StatusCode == HttpStatusCode.OK && profile.GetUsageHistory().Any(entry => entry.Kind == UsageKind.Authentication
                    && entry.Scope == "https://mpass.gov.md" && entry.Result == UsageResult.Signed), "Authentication signing was missing or mislabeled in history.");
            }
            await Expect(HttpMethod.Post, "/v1/host/stop", 202, origin: null, bearer: ApiKey);
            Check(app.Lifetime.ApplicationStopping.IsCancellationRequested, "native controller stop requests graceful host shutdown");
            await Expect(HttpMethod.Post, "/v1/sign/hash", 503, Json(hashInput));
        }
        finally
        {
            await app.StopAsync();
            var history = profile.GetUsageHistory();
            Check(history.Any(entry => entry.Result == UsageResult.Signed && entry.Kind == UsageKind.HashSigning && entry.Scope == Origin),
                "HTTP digest signing did not record its origin and outcome.");
            Check(history.All(entry => !entry.Scope.StartsWith("native:", StringComparison.Ordinal)), "History exposes a native control identity.");
            Directory.Delete(profileDirectory, recursive: true);
        }
        Console.WriteLine("HTTP boundary checks passed.");
        await CheckSessions();
        Console.WriteLine("HTTP boundary and session checks passed.");
    }

    private static async Task CheckSessions()
    {
        var clock = new TestClock();
        using var sessions = new SigningSessions(clock);
        string[] initial = Enumerable.Range(0, 8).Select(index => sessions.Submit("owner", "hash", () => [(byte)index])).ToArray();
        Check(!sessions.TryBeginShutdown(), "queued signing rejects shutdown atomically");
        try { sessions.Submit("owner", "hash", () => []); throw new InvalidOperationException("Queue capacity ignored."); }
        catch (SessionCapacityException) { }
        Check(await sessions.Get("other", "hash", initial[0], CancellationToken.None) is null, "session owner isolation");
        Check(await sessions.Get("owner", "pdf", initial[0], CancellationToken.None) is null, "session type isolation");
        await sessions.StartAsync(CancellationToken.None);
        try
        {
            foreach (string id in initial)
                Check(await sessions.Get("owner", "hash", id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)) is { Length: 1 }, "bounded queue drains");
            for (int index = 0; index < 12; index++)
            {
                string id = sessions.Submit("owner", "hash", () => [42]);
                Check((await sessions.Get("owner", "hash", id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)))![0] == 42, "consumption frees capacity beyond eight signatures");
                Check(await sessions.Get("owner", "hash", id, CancellationToken.None) is null, "result consumed once");
            }
            string expiring = sessions.Submit("owner", "hash", () => [1]);
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string barrierId = sessions.Submit("owner", "hash", () => { barrier.SetResult(); return [2]; });
            await barrier.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMinutes(6));
            Check(await sessions.Get("owner", "hash", expiring, CancellationToken.None) is null, "completed result expires");
            _ = await sessions.Get("owner", "hash", barrierId, CancellationToken.None);
            Check(sessions.TryBeginShutdown(), "completed signing permits shutdown");
            try { sessions.Submit("owner", "hash", () => []); throw new InvalidOperationException("Stopped queue accepted new signing."); }
            catch (SessionStoppingException) { }
        }
        finally { await sessions.StopAsync(CancellationToken.None); }

        using var expiredQueue = new SigningSessions(clock);
        bool executed = false;
        string expiredId = expiredQueue.Submit("owner", "hash", () => { executed = true; return [1]; });
        var waiting = expiredQueue.Get("owner", "hash", expiredId, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await expiredQueue.StartAsync(CancellationToken.None);
        try
        {
            try { await waiting.WaitAsync(TimeSpan.FromSeconds(5)); throw new InvalidOperationException("Expired queued signing ran."); }
            catch (OperationCanceledException) { }
            Check(!executed, "expired queued operation never reaches key");
        }
        finally { await expiredQueue.StopAsync(CancellationToken.None); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Server check failed: " + message);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset current = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan amount) => current += amount;
    }

    private sealed class TestConsent : ISigningConsent
    {
        public bool Allow { get; set; } = true;
        public int ConfirmCount { get; private set; }
        public int PinCount { get; private set; }
        public PdfSignatureAppearanceOptions? PdfAppearanceOverride { get; set; }
        public PdfSignatureAppearanceOptions? LastPdfDefaults { get; private set; }
        public bool Confirm(string requester, X509Certificate2 certificate, byte[] data, string operation) { ConfirmCount++; return Allow; }
        public PdfSigningConsentResult ConfirmPdf(string requester, X509Certificate2 certificate, byte[] data, PdfSignatureAppearanceOptions defaults)
        {
            LastPdfDefaults = defaults.Copy();
            return new(Confirm(requester, certificate, data, "PDF document signing"), (PdfAppearanceOverride ?? defaults).Copy());
        }
        public string RequestPin(string tokenLabel) { PinCount++; throw new InvalidOperationException("Synthetic HTTP tests must never request a real PIN."); }
    }

    private sealed class TestCatalog(X509Certificate2 certificate, RSA rsa) : ICertificateCatalog
    {
        public IReadOnlyList<string> DiscoveryErrors => ["synthetic-module.dll (64-bit process): SyntheticModuleError"];
        public CertificateModel Model { get; } = WindowsCertificates.Describe(certificate, "TEST", "test-key", true, false) with { Verified = 0, Trusted = true };
        public int OpenCount { get; private set; }
        public bool LastDiscoveryCanBeCanceled { get; private set; }
        public Exception? NextOpenError { get; set; }
        public List<CertificateModel> ExtraCertificates { get; set; } = [];
        public List<CertificateModel> Enumerate(bool privateOnly, bool validated, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastDiscoveryCanBeCanceled = cancellationToken.CanBeCanceled;
            return [Model, .. ExtraCertificates];
        }
        public SigningIdentity Open(CertificateModel selection)
        {
            OpenCount++;
            if (NextOpenError is { } error) { NextOpenError = null; throw error; }
            Check(selection.CertificateBase64 == Model.CertificateBase64, "selected synthetic certificate matches discovery");
            using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
            return new SigningIdentity(publicCertificate.CopyWithPrivateKey(rsa));
        }
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("External network access is forbidden in synthetic HTTP tests.");
    }
}
