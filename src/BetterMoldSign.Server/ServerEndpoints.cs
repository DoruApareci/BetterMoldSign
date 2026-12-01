using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

internal static class ServerEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/hello", () => Results.Text("Hello world"));
        app.MapGet("/certificates", (HttpRequest request, ICertificateCatalog catalog, CancellationToken cancellationToken) =>
            LegacyWire.Result(request, new { certificateModel = LegacyCandidates(request, catalog.Enumerate(Flag(request, "private_only", true), Flag(request, "validated", true), cancellationToken)) }, "CertificateListModel"));
        app.MapGet("/certificates/{providerId}", (HttpRequest request, string providerId, ICertificateCatalog catalog, CancellationToken cancellationToken) =>
            Results.Json(LegacyCandidates(request, catalog.Enumerate(Flag(request, "privateOnly", false), false, cancellationToken)).Where(c => c.ProviderId == providerId), LegacyWire.Json));
        app.MapPost("/certificates/refresh", () => Results.Ok());
        app.MapPost("/certificates/chain", async (HttpRequest request, CancellationToken token) =>
        {
            var selection = await LegacyWire.Read<CertificateModel>(request, token);
            using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(selection.CertificateBase64 ?? throw new ArgumentException("Certificate required.")));
            using var chain = WindowsCertificates.NewChain();
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.Build(certificate);
            return Results.Json(chain.ChainElements.Select(c => WindowsCertificates.Describe(c.Certificate, "CHAIN", c.Certificate.Thumbprint, false, false)).ToArray(), LegacyWire.Json);
        });
        app.MapPost("/sign", () => Results.StatusCode(501));
        app.MapPost("/sign/data", SignData);
        app.MapGet("/sign/data/{providerId}/{sessionId}/{type}", async (HttpRequest request, string providerId, string sessionId, string type,
            LocalRequestPolicy policy, SigningSessions sessions, CancellationToken token) =>
        {
            if (providerId != "PKCS11") return Results.NotFound();
            byte[]? data = await sessions.Get(policy.Owner(request)!, type, sessionId, token);
            return data is null ? Results.NotFound() : LegacyWire.Result(request, new { base64File = Convert.ToBase64String(data) }, "SignDataResponseModel");
        });
        app.MapGet("/v1/certificates", (HttpRequest request, IServiceProvider services, CancellationToken cancellationToken) => Results.Json(ServerApplication.DiscoverCertificates(services, cancellationToken, passive: Flag(request, "passive", false)), LegacyWire.Json));
        app.MapGet("/v1/host/status", (HttpRequest request, ServerOptions options) =>
            IsNativeController(request, options) ? Results.Ok(new { status = "running", processId = Environment.ProcessId }) : Results.Unauthorized());
        app.MapGet("/v1/host/certificates", (HttpRequest request, ServerOptions options, IServiceProvider services, CancellationToken cancellationToken) =>
            IsNativeController(request, options)
                ? Results.Json(ServerApplication.DiscoverCertificates(services, cancellationToken, includeDisabled: true, passive: Flag(request, "passive", false)), LegacyWire.Json)
                : Results.Unauthorized());
        app.MapGet("/v1/host/cards", (HttpRequest request, ServerOptions options) =>
            IsNativeController(request, options) ? Results.Json(SmartCardDiscovery.Discover(), LegacyWire.Json) : Results.Unauthorized());
        app.MapPost("/v1/host/stop", (HttpRequest request, ServerOptions options, SigningSessions sessions, IHostApplicationLifetime lifetime) =>
        {
            if (!IsNativeController(request, options)) return Results.Unauthorized();
            if (!sessions.TryBeginShutdown()) return Results.Conflict(new { error = "Signing or approval is still pending. Complete or cancel it before stopping the server." });
            lifetime.StopApplication();
            return Results.Accepted();
        });
        app.MapGet("/v1/providers", (ICertificateCatalog catalog, ServerOptions options, CancellationToken cancellationToken) =>
        {
            var certificates = catalog.Enumerate(false, false, cancellationToken);
            return Results.Json(new
            {
                processArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                windowsStore = "CurrentUser/My",
                configuredPkcs11Modules = options.Pkcs11Modules.Length,
                certificateCount = certificates.Count,
                discoveryErrors = catalog.DiscoveryErrors
            }, LegacyWire.Json);
        });
        app.MapGet("/v1/capabilities", () => Results.Json(new
        {
            providers = new[] { "Windows CurrentUser/My CSP/CNG", "Independent ePass2003 PC/SC (RSA-2048)", "Configured PKCS#11 modules" },
            documentFormats = new[] { "XAdES-BES/T (RSA)", "PAdES/PAdES-T (RSA/ECDSA, append mode)", "PDF-CMS" },
            hashSignatures = new[] { "RSA PKCS1/PSS", "ECDSA DER" },
            unsupported = new[] { "XAdES-C", "countersigning", "remote signing", "legacy file-system APIs", "server-managed PIN reuse" }
        }, LegacyWire.Json));
        app.MapPost("/v1/sign/hash", SignHash);
        app.MapPost("/v1/sign/pdf", SignBasicPdf);
        app.MapGet("/v1/sign/pdf/{sessionId}", async (HttpRequest request, string sessionId, LocalRequestPolicy policy, SigningSessions sessions, CancellationToken token) =>
        {
            var result = await sessions.Get(policy.Owner(request)!, "pdf-cms", sessionId, token);
            return result is null ? Results.NotFound() : Results.Json(new { base64File = Convert.ToBase64String(result), format = "PDF-CMS" }, LegacyWire.Json);
        });
        app.MapGet("/v1/sign/hash/{sessionId}", async (HttpRequest request, string sessionId, LocalRequestPolicy policy, SigningSessions sessions, CancellationToken token) =>
        {
            var result = await sessions.Get(policy.Owner(request)!, "hash", sessionId, token);
            return result is null ? Results.NotFound() : Results.Json(new { signature = Convert.ToBase64String(result) }, LegacyWire.Json);
        });
        app.MapFallback(() => Results.StatusCode(501));
    }

    private static async Task<IResult> SignData(HttpRequest request, LocalRequestPolicy policy, ICertificateCatalog catalog,
        ISigningConsent consent, SigningSessions sessions, ServerOptions options, IHttpClientFactory clients, SigningUsageHistory history, CancellationToken token)
    {
        var input = await LegacyWire.Read<SignDataInput>(request, token);
        if ((!input.SelectCertificateInReview && input.Certificate is null) || input.Data is null || input.Algorithm is null || input.SignFormat is null) throw new ArgumentException("Missing signing fields.");
        if (input.Data.Length > ((ServerOptions.MaximumDocumentBytes + 2) / 3) * 4) throw new BadHttpRequestException("Document too large.", 413);
        byte[] data = Convert.FromBase64String(input.Data);
        if (data.Length == 0 || data.Length > ServerOptions.MaximumDocumentBytes) throw new BadHttpRequestException("Invalid document size.", 413);
        bool allowSha1 = options.AllowLegacySha1 && ServerOptions.LegacyPortalOrigins.Contains(request.Headers.Origin.ToString(), StringComparer.Ordinal);
        var algorithm = SignatureAlgorithms.ParseHash(input.Algorithm, allowSha1);
        bool pdf = input.SignFormat.Equals("PAdES", StringComparison.OrdinalIgnoreCase) || input.SignFormat.Equals("PAdES-T", StringComparison.OrdinalIgnoreCase);
        if (input.SelectCertificateInReview && (!pdf || request.Headers.ContainsKey("Origin") || !IsNativeController(request, options)))
            throw new ArgumentException("Certificate selection is available only to the native PDF client.");
        if (!pdf)
        {
            using var selected = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(input.Certificate!.CertificateBase64 ?? throw new ArgumentException("Certificate required.")));
            var capabilities = CertificateSigningCapabilities.Inspect(selected);
            if (!capabilities.SupportsXades) throw new NotSupportedException("XAdES signing requires an RSA certificate. ECDSA remains available for PDF signing.");
            if (IsMpass(request) && !capabilities.HasMpassIdentity)
                throw new NotSupportedException("This certificate lacks the subject SERIALNUMBER identity required by MPass.");
        }
        bool timestamped = pdf || input.SignFormat.Equals("XAdES-T", StringComparison.OrdinalIgnoreCase);
        if (!input.SignFormat.Equals("XAdES-BES", StringComparison.OrdinalIgnoreCase) && !input.SignFormat.Equals("XAdES", StringComparison.OrdinalIgnoreCase) && !timestamped)
            throw new NotSupportedException("Supported document formats are XAdES-BES, XAdES-T, PAdES and PAdES-T.");
        if (timestamped && string.IsNullOrWhiteSpace(options.TimestampUrl)) throw new NotSupportedException("A trusted timestamp authority must be configured for XAdES-T.");
        if (algorithm != HashAlgorithmName.SHA256 && algorithm != HashAlgorithmName.SHA1) throw new NotSupportedException("XAdES supports SHA-256; legacy SHA-1 requires explicit configuration.");
        if (!string.IsNullOrEmpty(input.HttpCallBackURL) || !string.IsNullOrEmpty(input.HttpCallBackID)) throw new NotSupportedException("HTTP callbacks are disabled. Retrieve the result from Location.");
        // Legacy batch hints are accepted; every operation still gets consent and provider authentication.
        string owner = policy.Owner(request)!;
        string type = pdf ? "pdf" : "XAdES";
        UsageKind usageKind = !pdf && IsMpass(request) ? UsageKind.Authentication : UsageKind.DocumentSigning;
        if (input.PdfAppearance is not null && (!pdf || !IsNativeController(request, options)))
            throw new ArgumentException("Per-document appearance requires the native PDF client.");
        var appearanceDefaults = pdf ? CurrentAppearance(request, options) : null;
        if (input.PdfAppearance is not null) { input.PdfAppearance.Validate(); appearanceDefaults = input.PdfAppearance.Copy(); }
        string id = sessions.Submit(owner, type, () =>
        {
            byte[] Sign(SigningIdentity identity, PdfSignatureAppearanceOptions? appearance)
            {
                Func<byte[], byte[]>? timestamp = timestamped
                    ? new Rfc3161TimestampClient(clients.CreateClient("timestamp"), new Uri(options.TimestampUrl!)).GetTimestamp : null;
                if (pdf) return PdfSigning.Sign(data, identity.Certificate, identity.RsaKey, "PAdES-T", timestamp, appearance);
                return XadesSigning.Sign(data, identity.Certificate, input.Algorithm, input.SignatureType ?? "Detached", input.SignFormat,
                    input.SignatureReference, input.ContentType, identity.RsaKey, timestamp);
            }
            return input.SelectCertificateInReview
                ? SignWithPdfSelection(catalog, consent, owner, data, appearanceDefaults!, Sign, history)
                : SignWithApproval(catalog, consent, input.Certificate!, owner, data,
                    pdf ? "PDF document signing" : "XAdES document signing", appearanceDefaults, Sign, history, usageKind);
        });
        request.HttpContext.Response.Headers["sessionId"] = id;
        return Results.Created($"{request.Scheme}://{request.Host}/sign/data/PKCS11/{id}/{type}", (object?)null);
    }

    private static async Task<IResult> SignHash(HttpRequest request, LocalRequestPolicy policy, ICertificateCatalog catalog,
        ISigningConsent consent, SigningSessions sessions, ServerOptions options, SigningUsageHistory history, CancellationToken token)
    {
        var input = await LegacyWire.Read<SignHashInput>(request, token);
        if (input.Certificate is null || input.Digest is null || input.Algorithm is null) throw new ArgumentException("Missing signing fields.");
        byte[] hash = Convert.FromBase64String(input.Digest);
        var algorithm = SignatureAlgorithms.ParseHash(input.Algorithm);
        if (hash.Length != (algorithm == HashAlgorithmName.SHA256 ? 32 : algorithm == HashAlgorithmName.SHA384 ? 48 : algorithm == HashAlgorithmName.SHA512 ? 64 : 20)) throw new ArgumentException("Digest length mismatch.");
        string owner = policy.Owner(request)!;
        UsageKind kind = IsMpass(request) ? UsageKind.Authentication : UsageKind.HashSigning;
        string id = sessions.Submit(owner, "hash", () => SignWithApproval(catalog, consent, input.Certificate, owner, hash,
            "raw digest signing (document contents unavailable)", null, (identity, _) =>
                SignatureAlgorithms.SignHash(identity, hash, input.Algorithm, input.Padding), history, kind));
        request.HttpContext.Response.Headers["sessionId"] = id;
        return Results.Created($"{request.Scheme}://{request.Host}/v1/sign/hash/{id}", (object?)null);
    }

    private static async Task<IResult> SignBasicPdf(HttpRequest request, LocalRequestPolicy policy, ICertificateCatalog catalog,
        ISigningConsent consent, SigningSessions sessions, ServerOptions options, SigningUsageHistory history, CancellationToken token)
    {
        var input = await LegacyWire.Read<SignDataInput>(request, token);
        if (input.Certificate is null || input.Data is null) throw new ArgumentException("Missing signing fields.");
        if (!string.Equals(input.SignFormat, "PDF-CMS", StringComparison.Ordinal)) throw new ArgumentException("Explicitly select PDF-CMS. This endpoint does not provide PAdES conformance.");
        byte[] data = Convert.FromBase64String(input.Data);
        if (data.Length == 0 || data.Length > ServerOptions.MaximumDocumentBytes) throw new BadHttpRequestException("Invalid document size.", 413);
        string owner = policy.Owner(request)!;
        var appearanceDefaults = CurrentAppearance(request, options);
        string id = sessions.Submit(owner, "pdf-cms", () => SignWithApproval(catalog, consent, input.Certificate, owner, data,
            "PDF document signing", appearanceDefaults, (identity, appearance) =>
                PdfSigning.Sign(data, identity.Certificate, identity.RsaKey, appearance: appearance), history));
        request.HttpContext.Response.Headers["sessionId"] = id;
        return Results.Created($"{request.Scheme}://{request.Host}/v1/sign/pdf/{id}", (object?)null);
    }

    internal static byte[] SignWithApproval(ICertificateCatalog catalog, ISigningConsent consent, CertificateModel selection, string owner,
        byte[] data, string operation, PdfSignatureAppearanceOptions? defaults, Func<SigningIdentity, PdfSignatureAppearanceOptions?, byte[]> sign,
        SigningUsageHistory? history = null, UsageKind usageKind = UsageKind.DocumentSigning)
    {
        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(selection.CertificateBase64 ?? throw new ArgumentException("Certificate required.")));
        WindowsCertificates.EnsureSigningUsage(certificate);
        bool requiresPin = catalog.RequiresSigningPin(selection);
        using var approval = consent.ApproveSigning(owner, certificate, data, operation, requiresPin, defaults);
        if (defaults is not null && approval.Appearance is null) throw new OperationCanceledException("PDF approval is missing.");
        if (approval.Appearance?.Enabled == true) approval.Appearance.Validate();
        byte[] Perform()
        {
            using var identity = catalog.Open(selection, approval.TakePin);
            EnsureSameCertificate(certificate, identity);
            return sign(identity, approval.Appearance);
        }
        return history is null ? Perform() : history.Run(certificate, selection.ProviderId, owner, usageKind, approval.AppearanceProfileName, Perform);
    }

    internal static byte[] SignWithPdfSelection(ICertificateCatalog catalog, ISigningConsent consent, string owner, byte[] data,
        PdfSignatureAppearanceOptions defaults, Func<SigningIdentity, PdfSignatureAppearanceOptions?, byte[]> sign, SigningUsageHistory? history = null)
    {
        var choices = new List<PdfSigningCertificateChoice>();
        foreach (var candidate in catalog.Enumerate(true, false))
        {
            if (!candidate.PrivateKeyPresent && !WindowsCertificates.IsDirectTokenProvider(candidate.ProviderId)) continue;
            try
            {
                using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(candidate.CertificateBase64!));
                WindowsCertificates.EnsureSigningUsage(certificate);
                using var rsa = certificate.GetRSAPublicKey(); using var ec = certificate.GetECDsaPublicKey();
                if (rsa is null && (WindowsCertificates.IsDirectTokenProvider(candidate.ProviderId) || ec is null)) continue;
                choices.Add(new(candidate, catalog.RequiresSigningPin(candidate)));
            }
            catch (Exception error) when (error is CryptographicException or ArgumentException or FormatException or NotSupportedException) { }
        }
        if (choices.Count == 0) throw new NotSupportedException("No enabled signing certificate is available. Connect your token or enable a certificate in App configuration.");
        var offered = choices.OrderByDescending(value => WindowsCertificates.IsDirectTokenProvider(value.Certificate.ProviderId)).ToArray();
        using var approval = consent.ApprovePdfSelection(owner, offered, data, defaults);
        var selected = offered.SingleOrDefault(value => value.Certificate == approval.Certificate)
            ?? throw new CryptographicException("The approved certificate was not offered for this document.");
        if (approval.Appearance is null) throw new OperationCanceledException("PDF approval is missing.");
        approval.Appearance.Validate();
        if (catalog.RequiresSigningPin(selected.Certificate) != selected.RequiresPin)
            throw new CryptographicException("The certificate's authentication requirements changed. Review a new request.");
        using var approved = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(selected.Certificate.CertificateBase64!));
        byte[] Perform()
        {
            using var identity = catalog.Open(selected.Certificate, approval.TakePin);
            EnsureSameCertificate(approved, identity);
            return sign(identity, approval.Appearance);
        }
        return history is null ? Perform() : history.Run(approved, selected.Certificate.ProviderId, owner,
            UsageKind.DocumentSigning, approval.AppearanceProfileName, Perform);
    }

    private static void EnsureSameCertificate(X509Certificate2 approved, SigningIdentity identity)
    {
        if (!CryptographicOperations.FixedTimeEquals(approved.RawData, identity.Certificate.RawData))
            throw new CryptographicException("The provider certificate does not match the certificate approved by the user.");
    }

    private static PdfSignatureAppearanceOptions CurrentAppearance(HttpRequest request, ServerOptions options) =>
        (request.HttpContext.RequestServices.GetService<ProfileDatabase>()?.LoadSettings().PdfSignatureAppearance
            ?? options.PdfSignatureAppearance).Copy();

    private static bool IsNativeController(HttpRequest request, ServerOptions options)
    {
        string? key = options.NativeApiKey;
        return !string.IsNullOrEmpty(key) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString()), Encoding.UTF8.GetBytes("Bearer " + key));
    }

    private static bool Flag(HttpRequest request, string name, bool fallback) =>
        !request.Query.TryGetValue(name, out var value) ? fallback : value.ToString() is "1" || value.ToString().Equals("true", StringComparison.OrdinalIgnoreCase);

    private static bool IsMpass(HttpRequest request) => request.Headers.Origin.ToString() is
        "https://mpass.gov.md" or "https://testmpass.gov.md" or "https://mpass.dev.egov.md" or "https://mpass.staging.egov.md";

    private static List<CertificateModel> LegacyCandidates(HttpRequest request, List<CertificateModel> certificates) =>
        !IsMpass(request) ? certificates : certificates.Where(certificate =>
        {
            var capabilities = CertificateSigningCapabilities.Inspect(certificate);
            return capabilities.SupportsXades && capabilities.HasMpassIdentity;
        }).ToList();
}
