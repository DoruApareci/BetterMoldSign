using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

public sealed class PdfSigningCertificateChoice
{
    public PdfSigningCertificateChoice(CertificateModel certificate, bool requiresPin)
    {
        Certificate = certificate; RequiresPin = requiresPin;
        using var value = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certificate.CertificateBase64!));
        Name = value.GetNameInfo(X509NameType.SimpleName, false);
        Issuer = value.GetNameInfo(X509NameType.SimpleName, true);
        Expiry = value.NotAfter.ToString("yyyy-MM-dd");
        Sha256 = value.GetCertHashString(HashAlgorithmName.SHA256);
        string provider = WindowsCertificates.IsDirectTokenProvider(certificate.ProviderId) ? "USB token/card" : "Windows";
        DisplayName = $"{Name} · {provider} · {Issuer} · {Sha256[..8]}";
    }
    public CertificateModel Certificate { get; }
    public bool RequiresPin { get; }
    public string Name { get; }
    public string Issuer { get; }
    public string Expiry { get; }
    public string Sha256 { get; }
    public string DisplayName { get; }
}
