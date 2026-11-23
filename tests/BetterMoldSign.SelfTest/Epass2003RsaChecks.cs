using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class Epass2003RsaChecks
{
    public static void Run()
    {
        using var syntheticKey = RSA.Create(2048);
        RSAParameters publicKey = syntheticKey.ExportParameters(false);
        RSAParameters privateKey = syntheticKey.ExportParameters(true);
        int operations = 0;
        using var key = new Epass2003RsaKey(publicKey, block =>
        {
            operations++;
            Check(block.Length == 256 && block[0] == 0 && block[1] == 1 && block[2] == 0xFF,
                "Raw RSA operation did not receive a modulus-sized type-1 block.");
            return RawPrivateOperation(privateKey, block);
        });

        Check(key.KeySize == syntheticKey.KeySize, "RSA key size did not match the selected public key.");
        RSAParameters exported = key.ExportParameters(false);
        Check(exported.Modulus!.SequenceEqual(publicKey.Modulus!) && exported.Exponent!.SequenceEqual(publicKey.Exponent!) &&
            exported.D is null, "RSA export did not preserve only public parameters.");
        exported.Modulus![0] ^= 0xFF;
        publicKey.Modulus![0] ^= 0xFF;
        Reject<NotSupportedException>(() => key.ExportParameters(true));

        var padding = RSASignaturePadding.Pkcs1;
        var sha256 = HashAlgorithmName.SHA256;
        byte[] hash = SHA256.HashData("synthetic digest"u8);
        Reject<CryptographicException>(() => key.SignHash(hash[..^1], sha256, padding));
        Reject<CryptographicException>(() => key.SignHash(hash, new HashAlgorithmName("MD5"), padding));
        Reject<CryptographicException>(() => key.SignHash(hash, sha256, RSASignaturePadding.Pss));
        Check(!key.TrySignHash(hash, new byte[255], sha256, padding, out int written) && written == 0 && operations == 0,
            "Rejected RSA requests reached the private operation.");

        foreach (var (digest, algorithm) in new[]
        {
            (SHA1.HashData("synthetic digest"u8), HashAlgorithmName.SHA1), (hash, sha256),
            (SHA384.HashData("synthetic digest"u8), HashAlgorithmName.SHA384),
            (SHA512.HashData("synthetic digest"u8), HashAlgorithmName.SHA512)
        })
        {
            int before = operations;
            byte[] signature = key.SignHash(digest, algorithm, padding);
            Check(operations == before + 1 && syntheticKey.VerifyHash(digest, signature, algorithm, padding),
                "Raw RSA signing failed verification or invoked the private operation more than once.");
        }
        var destination = new byte[256];
        Check(key.TrySignHash(hash, destination, sha256, padding, out written) && written == 256 && operations == 5 &&
            syntheticKey.VerifyHash(hash, destination, sha256, padding), "Span RSA signing failed verification.");

        using var otherKey = RSA.Create(2048);
        RSAParameters otherPrivateKey = otherKey.ExportParameters(true);
        using var wrongKey = new Epass2003RsaKey(syntheticKey.ExportParameters(false), block => RawPrivateOperation(otherPrivateKey, block));
        using var wrongLength = new Epass2003RsaKey(syntheticKey.ExportParameters(false), _ => new byte[255]);
        Reject<CryptographicException>(() => wrongKey.SignHash(hash, sha256, padding));
        Reject<CryptographicException>(() => wrongLength.SignHash(hash, sha256, padding));

        using var source = new CertificateRequest("CN=Synthetic raw RSA key", syntheticKey, sha256, padding)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = X509CertificateLoader.LoadCertificate(source.RawData);
        var cms = new SignedCms(new ContentInfo("synthetic CMS content"u8.ToArray()));
        cms.ComputeSignature(new CmsSigner(certificate) { PrivateKey = key, IncludeOption = X509IncludeOption.EndCertOnly });
        cms.CheckSignature(verifySignatureOnly: true);
        Check(operations == 6, "CMS signing did not use exactly one private operation.");

        key.Dispose();
        Reject<ObjectDisposedException>(() => key.SignHash(hash, sha256, padding));
        Check(operations == 6, "Disposed RSA key invoked the private operation.");
        Console.WriteLine("Independent token RSA checks passed using synthetic keys.");
    }

    private static byte[] RawPrivateOperation(RSAParameters key, byte[] block)
    {
        var value = new BigInteger(block, isUnsigned: true, isBigEndian: true);
        var exponent = new BigInteger(key.D!, isUnsigned: true, isBigEndian: true);
        var modulus = new BigInteger(key.Modulus!, isUnsigned: true, isBigEndian: true);
        byte[] unpadded = BigInteger.ModPow(value, exponent, modulus).ToByteArray(isUnsigned: true, isBigEndian: true);
        var signature = new byte[block.Length];
        unpadded.CopyTo(signature, signature.Length - unpadded.Length);
        return signature;
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
