using System.Formats.Asn1;
using System.Security.Cryptography;

namespace BetterMoldSign.Core;

public sealed class Epass2003RsaKey : RSA
{
    private readonly RSA verifier;
    private readonly Func<byte[], byte[]> rawPrivateOperation;
    private bool disposed;

    public Epass2003RsaKey(RSAParameters publicKey, Func<byte[], byte[]> rawPrivateOperation)
    {
        ArgumentNullException.ThrowIfNull(rawPrivateOperation);
        this.rawPrivateOperation = rawPrivateOperation;
        verifier = RSA.Create(new RSAParameters { Modulus = publicKey.Modulus, Exponent = publicKey.Exponent });
    }

    public override int KeySize
    {
        get => verifier.KeySize;
        set => throw new NotSupportedException();
    }

    public override KeySizes[] LegalKeySizes => verifier.LegalKeySizes;

    public override byte[] SignHash(byte[] hash, HashAlgorithmName hashAlgorithm, RSASignaturePadding padding)
    {
        ArgumentNullException.ThrowIfNull(hash);
        return SignDigest(hash, hashAlgorithm, padding);
    }

    private byte[] SignDigest(ReadOnlySpan<byte> hash, HashAlgorithmName hashAlgorithm, RSASignaturePadding padding)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (padding != RSASignaturePadding.Pkcs1)
            throw new CryptographicException("The ePass RSA key requires PKCS#1 v1.5 signature padding.");

        var (oid, digestSize) = hashAlgorithm.Name switch
        {
            "SHA1" => ("1.3.14.3.2.26", 20),
            "SHA256" => ("2.16.840.1.101.3.4.2.1", 32),
            "SHA384" => ("2.16.840.1.101.3.4.2.2", 48),
            "SHA512" => ("2.16.840.1.101.3.4.2.3", 64),
            _ => throw new CryptographicException("Unsupported hash algorithm for the ePass RSA key.")
        };
        if (hash.Length != digestSize)
            throw new CryptographicException("Digest length does not match the selected hash algorithm.");

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier(oid);
                writer.WriteNull();
            }
            writer.WriteOctetString(hash);
        }

        var block = new byte[GetMaxOutputSize()];
        int paddingLength = block.Length - writer.GetEncodedLength() - 3;
        if (paddingLength < 8)
            throw new CryptographicException("The RSA modulus is too short for this digest.");
        block[1] = 1;
        block.AsSpan(2, paddingLength).Fill(0xFF);
        writer.Encode(block.AsSpan(paddingLength + 3));

        byte[] signature = rawPrivateOperation(block);
        if (signature is null || signature.Length != block.Length || !verifier.VerifyHash(hash, signature, hashAlgorithm, padding))
            throw new CryptographicException("The ePass RSA signature did not verify against the selected public key.");
        return signature;
    }

    public override bool TrySignHash(ReadOnlySpan<byte> hash, Span<byte> destination, HashAlgorithmName hashAlgorithm,
        RSASignaturePadding padding, out int bytesWritten)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        bytesWritten = 0;
        if (destination.Length < GetMaxOutputSize()) return false;
        byte[] signature = SignDigest(hash, hashAlgorithm, padding);
        signature.CopyTo(destination);
        bytesWritten = signature.Length;
        return true;
    }

    public override bool VerifyHash(byte[] hash, byte[] signature, HashAlgorithmName hashAlgorithm, RSASignaturePadding padding) =>
        verifier.VerifyHash(hash, signature, hashAlgorithm, padding);

    public override bool VerifyHash(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> signature, HashAlgorithmName hashAlgorithm,
        RSASignaturePadding padding) => verifier.VerifyHash(hash, signature, hashAlgorithm, padding);

    public override RSAParameters ExportParameters(bool includePrivateParameters)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (includePrivateParameters) throw new NotSupportedException("The ePass RSA key cannot be exported.");
        return verifier.ExportParameters(false);
    }

    public override void ImportParameters(RSAParameters parameters) => throw new NotSupportedException();
    public override byte[] Encrypt(byte[] data, RSAEncryptionPadding padding) => throw new NotSupportedException();
    public override byte[] Decrypt(byte[] data, RSAEncryptionPadding padding) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        disposed = true;
        if (disposing) verifier.Dispose();
        base.Dispose(disposing);
    }
}
