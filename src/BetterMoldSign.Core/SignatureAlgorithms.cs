using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Core;

public static class SignatureAlgorithms
{
    public static HashAlgorithmName ParseHash(string algorithm, bool allowSha1 = false) => algorithm.ToUpperInvariant() switch
    {
        "SHA256" or "SHA-256" or "SHA256WITHRSA" or "SHA256WITHECDSA" or "HTTP://WWW.W3.ORG/2001/04/XMLENC#SHA256" => HashAlgorithmName.SHA256,
        "SHA384" or "SHA-384" or "SHA384WITHRSA" or "SHA384WITHECDSA" => HashAlgorithmName.SHA384,
        "SHA512" or "SHA-512" or "SHA512WITHRSA" or "SHA512WITHECDSA" => HashAlgorithmName.SHA512,
        "SHA1" or "SHA-1" or "SHA1WITHRSA" when allowSha1 => HashAlgorithmName.SHA1,
        _ => throw new ArgumentException("Unsupported hash algorithm. SHA-1 requires explicit local configuration.")
    };

    public static byte[] SignHash(SigningIdentity identity, byte[] hash, string algorithm, string padding = "PKCS1", bool allowSha1 = false)
    {
        var name = ParseHash(algorithm, allowSha1);
        int expected = name == HashAlgorithmName.SHA256 ? 32 : name == HashAlgorithmName.SHA384 ? 48 : name == HashAlgorithmName.SHA512 ? 64 : 20;
        if (hash.Length != expected) throw new ArgumentException("Digest length does not match the selected algorithm.");
        using var rsa = identity.RsaKey is null ? identity.Certificate.GetRSAPrivateKey() : null;
        if (identity.RsaKey is not null || rsa is not null)
        {
            var mode = padding.ToUpperInvariant() switch
            {
                "PKCS1" => RSASignaturePadding.Pkcs1, "PSS" => RSASignaturePadding.Pss,
                _ => throw new ArgumentException("RSA padding must be PKCS1 or PSS.")
            };
            return (identity.RsaKey ?? rsa)!.SignHash(hash, name, mode);
        }
        using var ecdsa = identity.Certificate.GetECDsaPrivateKey() ?? throw new NotSupportedException("Only RSA and ECDSA keys are supported.");
        if (padding != "PKCS1") throw new ArgumentException("RSA padding cannot be selected for an ECDSA certificate.");
        return ecdsa.SignHash(hash, DSASignatureFormat.Rfc3279DerSequence);
    }
}
