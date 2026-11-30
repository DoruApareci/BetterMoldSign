namespace BetterMoldSign.Core;

public sealed class ServerOptions
{
    public static IReadOnlyList<string> LegacyPortalOrigins { get; } = Array.AsReadOnly(new[]
    {
        "https://msign.gov.md", "https://mpass.gov.md", "https://testmsign.gov.md", "https://testmpass.gov.md",
        "https://mpass.dev.egov.md", "https://mpass.staging.egov.md", "https://msign.dev.egov.md", "https://msign.staging.egov.md"
    });

    public int HttpPort { get; set; } = 18480;
    public int HttpsPort { get; set; } = 18443;
    public string? TlsCertificatePath { get; set; }
    public string? TlsCertificatePassword { get; set; }
    public string? NativeApiKey { get; set; }
    public string ApplicationTheme { get; set; } = "System";
    public string ApplicationLanguage { get; set; } = "en";
    public string PreviewInformationLayout { get; set; } = "Top";
    public string? ManagedTlsCertificateSha256 { get; set; }
    public string[] AllowedOrigins { get; set; } = [.. LegacyPortalOrigins];
    public string[] Pkcs11Modules { get; set; } = [];
    public string[] HiddenCertificateSha256 { get; set; } = [];
    public string[] DisabledCertificateSha256 { get; set; } = [];
    public bool AllowLegacySha1 { get; set; } = true;
    public bool StartServerOnAppLaunch { get; set; } = true;
    public string? TimestampUrl { get; set; } = "http://tsp.pki.gov.md/moldsign2/";
    public PdfSignatureAppearanceOptions PdfSignatureAppearance { get; set; } = new();
    public const int MaximumDocumentBytes = 10 * 1024 * 1024;
    public const int MaximumRequestBytes = 15 * 1024 * 1024;

    public void Validate()
    {
        if (PreviewInformationLayout is not ("Top" or "Side"))
            throw new ArgumentException("The preview information layout must be Top or Side.");
        if (ApplicationLanguage is not ("en" or "ro" or "ru"))
            throw new ArgumentException("The application language must be en, ro, or ru.");
        if (ApplicationTheme is not ("System" or "Light" or "Dark"))
            throw new ArgumentException("The application theme must be System, Light, or Dark.");
        if (HttpPort is < 0 or > 65535 || HttpsPort is < 0 or > 65535)
            throw new ArgumentException("Listener ports must be between 0 and 65535; 0 disables a listener.");
        bool tls = !string.IsNullOrWhiteSpace(TlsCertificatePath);
        if (HttpPort == 0 && !tls) throw new ArgumentException("Enable an HTTP listener or configure HTTPS.");
        if (tls)
        {
            if (HttpsPort == 0 || HttpsPort == HttpPort) throw new ArgumentException("HTTPS needs its own enabled port.");
            if (!Path.IsPathFullyQualified(TlsCertificatePath!) || !File.Exists(TlsCertificatePath))
                throw new ArgumentException("The TLS certificate must be an existing absolute PFX path.");
        }
        if (!string.IsNullOrWhiteSpace(TimestampUrl) && (!Uri.TryCreate(TimestampUrl, UriKind.Absolute, out var tsa)
            || tsa.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(tsa.UserInfo) || !string.IsNullOrEmpty(tsa.Fragment)))
            throw new ArgumentException("The timestamp URL must be an absolute HTTP or HTTPS URL without credentials or a fragment.");
        if (Pkcs11Modules is null || Pkcs11Modules.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)))
            throw new ArgumentException("PKCS#11 modules must use absolute local paths.");
        if (AllowedOrigins is null || AllowedOrigins.Any(origin => !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Contains('*') || uri.UserInfo.Length != 0
            || uri.GetLeftPart(UriPartial.Authority) != origin))
            throw new ArgumentException("Allowed websites must use exact HTTPS origins without paths, credentials, queries, fragments, or wildcards.");
        if (NativeApiKey is not null && (string.IsNullOrWhiteSpace(NativeApiKey) || NativeApiKey.Any(char.IsControl)))
            throw new ArgumentException("The native API key must be nonempty and contain no control characters.");
        if (PdfSignatureAppearance is null) throw new ArgumentException("PDF appearance settings are required.");
        PdfSignatureAppearance.Validate();
    }
}
