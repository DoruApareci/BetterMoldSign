using BetterMoldSign.Core;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Server;

public interface ICertificateCatalog
{
    IReadOnlyList<string> DiscoveryErrors => [];
    List<CertificateModel> Enumerate(bool privateOnly, bool validated, CancellationToken cancellationToken = default);
    List<CertificateModel> EnumerateAll(CancellationToken cancellationToken = default) => Enumerate(false, false, cancellationToken);
    List<CertificateModel> EnumeratePassive(CancellationToken cancellationToken = default) => Enumerate(false, false, cancellationToken);
    List<CertificateModel> EnumeratePassiveAll(CancellationToken cancellationToken = default) => EnumerateAll(cancellationToken);
    void ChangePin(CertificateModel certificate, CancellationToken token) =>
        throw new NotSupportedException("PIN change is unavailable for this token provider.");
    bool RequiresSigningPin(CertificateModel certificate) => false;
    SigningIdentity Open(CertificateModel certificate);
    SigningIdentity Open(CertificateModel certificate, Func<string, byte[]> operationPin) => Open(certificate);
}

public sealed class CertificateCatalog(ServerOptions options, ISigningConsent consent, ProfileDatabase? profile = null) : ICertificateCatalog, IDisposable
{
    private readonly Pkcs11Certificates tokens = new(options.Pkcs11Modules, _ => throw new OperationCanceledException("Local signing approval required."));
    private readonly Epass2003Certificates epass = new(_ => throw new OperationCanceledException("Local signing approval required."));
    public IReadOnlyList<string> DiscoveryErrors => [.. tokens.DiscoveryErrors, .. epass.DiscoveryErrors];
    public List<CertificateModel> Enumerate(bool privateOnly, bool validated, CancellationToken cancellationToken = default) =>
        EnumerateAllowed(privateOnly, validated, cancellationToken, passive: false);
    public List<CertificateModel> EnumerateAll(CancellationToken cancellationToken = default) => EnumerateProviders(false, false, cancellationToken);
    public List<CertificateModel> EnumeratePassive(CancellationToken cancellationToken = default) =>
        EnumerateAllowed(false, false, cancellationToken, passive: true);
    public List<CertificateModel> EnumeratePassiveAll(CancellationToken cancellationToken = default) =>
        EnumerateProviders(false, false, cancellationToken, passive: true);

    private List<CertificateModel> EnumerateAllowed(bool privateOnly, bool validated, CancellationToken cancellationToken, bool passive)
    {
        var preferences = Preferences();
        return EnumerateProviders(privateOnly, validated, cancellationToken, passive).Where(c => IsAllowed(c, preferences)).ToList();
    }

    private List<CertificateModel> EnumerateProviders(bool privateOnly, bool validated, CancellationToken cancellationToken, bool passive = false) =>
        WindowsCertificates.Enumerate(privateOnly, validated).Concat(tokens.Enumerate(false, validated, cancellationToken)
            .Concat(passive ? epass.EnumerateCached(validated, cancellationToken) : epass.Enumerate(validated, cancellationToken))
            .Where(c => !privateOnly || c.PrivateKeyPresent || IsSigningCandidate(c))).ToList();

    private IReadOnlyList<CertificatePreference> Preferences() => profile?.GetCertificatePreferences()
        ?? options.HiddenCertificateSha256.Select(hash => new CertificatePreference(hash, false, true))
            .Concat(options.DisabledCertificateSha256.Select(hash => new CertificatePreference(hash, true, false))).ToArray();

    private static bool IsAllowed(CertificateModel certificate, IReadOnlyList<CertificatePreference> preferences)
    {
        if (preferences.Count == 0) return true;
        if (certificate.CertificateBase64 is null) return false;
        string hash = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(certificate.CertificateBase64)));
        return !preferences.Any(value => string.Equals(hash, value.Sha256, StringComparison.OrdinalIgnoreCase) && (!value.Visible || !value.Enabled));
    }

    private static bool IsSigningCandidate(CertificateModel candidate)
    {
        // Tokens can hide private objects until login; public signing certificates remain selectable.
        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(candidate.CertificateBase64!));
        try
        {
            WindowsCertificates.EnsureSigningUsage(certificate);
            using var key = certificate.GetRSAPublicKey();
            return key is not null;
        }
        catch (CryptographicException) { return false; }
    }
    public void ChangePin(CertificateModel certificate, CancellationToken token) =>
        tokens.ChangePin(certificate, consent.RequestPinChange, token);

    public bool RequiresSigningPin(CertificateModel certificate)
    {
        if (!IsAllowed(certificate, Preferences())) throw new CryptographicException("The selected certificate is disabled or hidden in this profile.");
        if (certificate.ProviderId == "MSCSP") return false;
        if (certificate.ProviderId?.StartsWith("PKCS11:", StringComparison.Ordinal) == true) return tokens.RequiresSigningPin(certificate);
        if (certificate.ProviderId?.StartsWith(Epass2003Certificates.ProviderPrefix, StringComparison.Ordinal) == true)
        {
            string der = Convert.ToBase64String(Convert.FromBase64String(certificate.CertificateBase64 ?? throw new ArgumentException("Certificate required.")));
            if (epass.Enumerate(false).Any(candidate => candidate.ProviderId == certificate.ProviderId && candidate.CertificateBase64 == der &&
                (certificate.CertificateId is null || string.Equals(certificate.CertificateId, candidate.CertificateId, StringComparison.OrdinalIgnoreCase))))
                return true;
            throw new CryptographicException("The selected certificate is unavailable on this token. Refresh certificates.");
        }
        throw new ArgumentException("Unknown certificate provider.", nameof(certificate));
    }

    public SigningIdentity Open(CertificateModel certificate) =>
        Open(certificate, _ => throw new OperationCanceledException("Local signing approval required."));

    public SigningIdentity Open(CertificateModel certificate, Func<string, byte[]> operationPin)
    {
        if (!IsAllowed(certificate, Preferences())) throw new CryptographicException("The selected certificate is disabled or hidden in this profile.");
        return certificate.ProviderId switch
        {
            "MSCSP" => WindowsCertificates.Open(certificate),
            string provider when provider.StartsWith(Epass2003Certificates.ProviderPrefix, StringComparison.Ordinal) => epass.Open(certificate, () =>
            {
                if (!IsAllowed(certificate, Preferences())) throw new CryptographicException("The selected certificate is disabled or hidden in this profile.");
            }, operationPin),
            string provider when provider.StartsWith("PKCS11:", StringComparison.Ordinal) => tokens.Open(certificate, operationPin),
            _ => throw new ArgumentException("Unknown certificate provider.", nameof(certificate))
        };
    }

    public void Dispose()
    {
        try { epass.Dispose(); }
        finally { tokens.Dispose(); }
    }
}
