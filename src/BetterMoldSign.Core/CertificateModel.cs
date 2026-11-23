using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Core;

public sealed record CertificateModel
{
    public string? CertificateId { get; init; }
    public string? Label { get; init; }
    public string? ProviderId { get; init; }
    public string? Policy { get; init; }
    public string? CertificateName { get; init; }
    public string? SubjectDN { get; init; }
    public string? IssuerDN { get; init; }
    public bool Authority { get; init; }
    public bool Trusted { get; init; }
    public int Verified { get; init; } = -1;
    public bool PrivateKeyPresent { get; init; }
    public string? KeyAvailability { get; init; }
    public string? CertificateBase64 { get; init; }
}

public sealed class SigningIdentity(X509Certificate2 certificate, RSA? rsaKey = null, Action? release = null) : IDisposable
{
    private int disposed;
    public X509Certificate2 Certificate { get; } = certificate;
    public RSA? RsaKey { get; } = rsaKey;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { RsaKey?.Dispose(); }
        finally { try { Certificate.Dispose(); } finally { release?.Invoke(); } }
    }
}
