using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Core;

public static class WindowsCertificates
{
    public static List<CertificateModel> Enumerate(bool privateOnly = true, bool validated = true)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var result = new List<CertificateModel>();
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
            {
                if (privateOnly && !certificate.HasPrivateKey) continue;
                var model = Describe(certificate, "MSCSP", certificate.GetCertHashString(HashAlgorithmName.SHA256), certificate.HasPrivateKey, validated);
                if (!validated || model.Verified == 0) result.Add(model);
            }
        }
        return result.DistinctBy(c => c.CertificateBase64).ToList();
    }

    public static SigningIdentity Open(CertificateModel selection)
    {
        if (selection.ProviderId != "MSCSP") throw new ArgumentException("Unknown certificate provider.");
        byte[]? encoded = selection.CertificateBase64 is null ? null : Convert.FromBase64String(selection.CertificateBase64);
        if (encoded is null && string.IsNullOrEmpty(selection.CertificateId)) throw new ArgumentException("Select a certificate returned by this server.");
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        X509Certificate2? selected = null;
        foreach (var certificate in store.Certificates)
        {
            bool matches = encoded is not null
                ? CryptographicOperations.FixedTimeEquals(certificate.RawData, encoded)
                : string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), selection.CertificateId, StringComparison.OrdinalIgnoreCase);
            if (matches && certificate.HasPrivateKey && selected is null) selected = certificate;
            else certificate.Dispose();
        }
        if (selected is null) throw new CryptographicException("The selected certificate or private key is unavailable. Refresh certificates and check middleware.");
        try { EnsureSigningUsage(selected); return new SigningIdentity(selected); }
        catch { selected.Dispose(); throw; }
    }

    public static void EnsureSigningUsage(X509Certificate2 certificate)
    {
        var now = DateTime.UtcNow;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            throw new CryptographicException("The selected certificate is outside its validity period.");
        var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (usage is not null && (usage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) == 0)
            throw new CryptographicException("The certificate key usage does not allow signing.");
        if (certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(c => c.CertificateAuthority))
            throw new CryptographicException("Certificate authority keys cannot be used by this server.");
    }

    public static CertificateModel Describe(X509Certificate2 certificate, string providerId, string id, bool hasPrivateKey, bool validate)
    {
        int verified = -1;
        bool trusted = false;
        if (validate)
        {
            using var chain = NewChain();
            trusted = chain.Build(certificate);
            var status = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (s, c) => s | c.Status);
            verified = trusted ? 0 : (status & X509ChainStatusFlags.Revoked) != 0 ? 2
                : (status & X509ChainStatusFlags.NotTimeValid) != 0 ? 1
                : (status & (X509ChainStatusFlags.OfflineRevocation | X509ChainStatusFlags.RevocationStatusUnknown)) != 0 ? 3 : 4;
        }
        return new CertificateModel
        {
            CertificateId = id, Label = id, ProviderId = providerId,
            CertificateName = GetDisplayName(certificate, providerId),
            SubjectDN = DistinguishedNames.ToRfc2253(certificate.SubjectName),
            IssuerDN = DistinguishedNames.ToRfc2253(certificate.IssuerName),
            Policy = FirstPolicy(certificate),
            Authority = certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(c => c.CertificateAuthority),
            Trusted = trusted, Verified = verified, PrivateKeyPresent = hasPrivateKey,
            KeyAvailability = hasPrivateKey ? "present" : "unconfirmed",
            CertificateBase64 = Convert.ToBase64String(certificate.RawData)
        };
    }

    public static bool IsDirectTokenProvider(string? providerId) => providerId is not null &&
        (providerId.StartsWith("PKCS11:", StringComparison.Ordinal) || providerId.StartsWith(Epass2003Certificates.ProviderPrefix, StringComparison.Ordinal));

    public static string GetDisplayName(X509Certificate2 certificate, string providerId, string? tokenLabel = null)
    {
        string source = providerId == "MSCSP" ? "Windows"
            : IsDirectTokenProvider(providerId) ? "USB token/card" : "Certificate";
        if (source == "USB token/card" && !string.IsNullOrWhiteSpace(tokenLabel)) source += " (" + tokenLabel.Trim() + ")";
        return $"{certificate.GetNameInfo(X509NameType.SimpleName, false)} | {source} | Issuer: {certificate.GetNameInfo(X509NameType.SimpleName, true)} | Expires: {certificate.NotAfter.ToUniversalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}";
    }

    public static X509Chain NewChain()
    {
        var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(3);
        return chain;
    }

    private static string? FirstPolicy(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions["2.5.29.32"];
        if (extension is null) return null;
        try
        {
            var reader = new AsnReader(extension.RawData, AsnEncodingRules.DER);
            var policies = reader.ReadSequence();
            return policies.HasData ? policies.ReadSequence().ReadObjectIdentifier() : null;
        }
        catch (AsnContentException) { return null; }
    }
}
