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
using BetterMoldSign.Core;
using BetterMoldSign.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

// Opt-in integration: synthetic key/challenge; only the configured STISC TSA is contacted.
internal static class MPassEndpointChecks
{
    private const string Origin = "https://mpass.gov.md";
    public static async Task Run()
    {
        using RSA rsa = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=Synthetic MPass endpoint,SERIALNUMBER=0000000000000", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var consent = new Approval();
        var catalog = new Catalog(certificate, rsa);
        var timestamp = new TimestampState();
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0)) { listener.Start(); port = ((IPEndPoint)listener.LocalEndpoint).Port; }
        await using var app = ServerApplication.Build([$"--Signing:HttpPort={port}", "--Signing:HttpsPort=0", "--Signing:TimestampUrl=http://tsp.pki.gov.md/moldsign2/"], builder =>
        {
            builder.Logging.ClearProviders();
            builder.Services.RemoveAll<ICertificateCatalog>(); builder.Services.AddSingleton<ICertificateCatalog>(catalog);
            builder.Services.RemoveAll<ISigningConsent>(); builder.Services.AddSingleton<ISigningConsent>(consent);
            builder.Services.AddHttpClient("timestamp").ConfigurePrimaryHttpMessageHandler(() => new TimestampHandler(timestamp));
        });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(60) };
            byte[] challenge = MPassCompatibilityChecks.CreateChallenge();
            async Task<HttpResponseMessage> Get(Uri location, string origin = Origin)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, location);
                request.Headers.Add("Origin", origin);
                return await http.SendAsync(request);
            }
            async Task<Uri> Submit()
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/sign/data");
                request.Headers.Add("Origin", Origin);
                request.Content = JsonContent.Create(new { algorithm = "SHA-1", certificate = catalog.Model, signatureType = "Embedded", contentType = "Text", signFormat = "XAdES-T", data = Convert.ToBase64String(challenge) }, options: LegacyWire.Json);
                using var response = await http.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.Created && (await response.Content.ReadAsByteArrayAsync()).Length == 0, "MPass requires an empty HTTP 201");
                Uri location = response.Headers.Location ?? throw new InvalidOperationException("Missing legacy Location.");
                Check(location.IsAbsoluteUri && location.Host == "127.0.0.1" && location.Port == port && location.AbsolutePath.EndsWith("/XAdES", StringComparison.Ordinal), "absolute result Location");
                Check(response.Headers.GetValues("Access-Control-Expose-Headers").Single().Contains("Location", StringComparison.Ordinal), "browser can read Location");
                return location;
            }
            Uri resultLocation = await Submit();
            await consent.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(catalog.Opens == 0 && timestamp.Calls == 0, "consent precedes key and TSA access");
            using (var wrongOwner = await Get(resultLocation, "https://testmpass.gov.md")) Check(wrongOwner.StatusCode == HttpStatusCode.NotFound, "result belongs to the requesting origin");
            Task<HttpResponseMessage> waiting = Get(resultLocation);
            await Task.Delay(100);
            Check(!waiting.IsCompleted, "single result GET waits for approval");
            consent.Release.Set();
            using (var result = await waiting)
            {
                string body = await result.Content.ReadAsStringAsync();
                Check(result.IsSuccessStatusCode, "timestamped result: " + (result.Headers.TryGetValues("error", out var errors) ? errors.Single() : result.StatusCode.ToString()));
                using var json = JsonDocument.Parse(body);
                byte[] xml = Convert.FromBase64String(json.RootElement.GetProperty("base64File").GetString()!);
                Check(MPassCompatibilityChecks.PreValidateXades(xml, Convert.ToBase64String(challenge)), "complete XAdES-T passes exact MPass prevalidator");
                VerifyTimestampAndCertificate(xml, certificate);
            }
            Check(catalog.Opens == 1 && timestamp.Calls == 1, "one key operation and TSA request");
            consent.Allowed = false;
            using (var denied = await Get(await Submit())) Check(!denied.IsSuccessStatusCode, "denied consent fails");
            Check(catalog.Opens == 1 && timestamp.Calls == 1, "denial never reaches key or TSA");
            consent.Allowed = true; timestamp.Fail = true;
            using (var failed = await Get(await Submit())) Check(!failed.IsSuccessStatusCode && !(await failed.Content.ReadAsStringAsync()).Contains("base64File", StringComparison.Ordinal), "TSA failure never returns an unstamped substitute");
            Console.WriteLine("Live TSA / synthetic MPass endpoint checks passed; no real key or MPass session used.");
        }
        finally { consent.Release.Set(); await app.StopAsync(); }
    }

    private static void VerifyTimestampAndCertificate(byte[] xml, X509Certificate2 certificate)
    {
        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        document.LoadXml(Encoding.UTF8.GetString(xml));
        Check(Convert.FromBase64String(document.GetElementsByTagName("X509Certificate", SignedXml.XmlDsigNamespaceUrl)[0]!.InnerText).AsSpan().SequenceEqual(certificate.RawData), "selected certificate DER preserved");
        XmlNode signatureValue = document.GetElementsByTagName("SignatureValue", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var transform = new XmlDsigC14NTransform();
        transform.LoadInput(signatureValue.SelectNodes(". | .//@* | .//node()")!);
        using var stream = (Stream)transform.GetOutput(typeof(Stream));
        using var canonical = new MemoryStream(); stream.CopyTo(canonical);
        byte[] token = Convert.FromBase64String(document.GetElementsByTagName("EncapsulatedTimeStamp", XadesSigning.XadesNamespace)[0]!.InnerText);
        Rfc3161TimestampClient.ValidateToken(token, canonical.ToArray());
        byte[] altered = canonical.ToArray(); altered[0] ^= 1;
        try { Rfc3161TimestampClient.ValidateToken(token, altered); throw new InvalidOperationException("Wrong timestamp imprint accepted."); }
        catch (CryptographicException) { }
    }
    private sealed class Approval : ISigningConsent, IDisposable
    {
        public bool Allowed { get; set; } = true;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);
        public bool Confirm(string requester, X509Certificate2 certificate, byte[] data, string operation)
        {
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Synthetic approval barrier timed out.");
            return Allowed;
        }
        public string RequestPin(string label) => throw new InvalidOperationException("No real PIN is allowed in this check.");
        public void Dispose() => Release.Dispose();
    }
    private sealed class Catalog(X509Certificate2 certificate, RSA key) : ICertificateCatalog
    {
        public int Opens { get; private set; }
        public CertificateModel Model { get; } = WindowsCertificates.Describe(certificate, "SYNTHETIC", "synthetic", true, false);
        public List<CertificateModel> Enumerate(bool privateOnly, bool validated, CancellationToken token = default) => [Model];
        public SigningIdentity Open(CertificateModel selection)
        {
            Check(selection.CertificateBase64 == Model.CertificateBase64, "key resolves the selected DER");
            Opens++;
            using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
            return new SigningIdentity(publicCertificate.CopyWithPrivateKey(key));
        }
    }
    private sealed class TimestampState { public int Calls; public bool Fail; }
    private sealed class TimestampHandler(TimestampState state) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            state.Calls++;
            return state.Fail ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)) : base.SendAsync(request, token);
        }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("MPass endpoint: " + message); }
}
