using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Core;

public sealed record Epass2003KeyMetadata(ushort KeyReference, byte[] ObjectId, RSAParameters PublicKey);

public static class Epass2003KeyBinding
{
    /// <summary>Requests attribute headers and selected public metadata slices only; never requests private-value bytes.</summary>
    public static Epass2003KeyMetadata ReadMetadata(int recordLength, Func<int, int, byte[]> readPublicRange)
    {
        ArgumentNullException.ThrowIfNull(readPublicRange);
        if (recordLength is <= 0 or > 32768) throw new InvalidDataException("Invalid key metadata record size.");
        var fields = new Dictionary<uint, (int Offset, int Length)>();
        int count = 0;
        for (int offset = 0; offset < recordLength;)
        {
            if (++count > 256 || recordLength - offset < 8) throw new InvalidDataException("Truncated or excessive key metadata headers.");
            byte[] header = Read(offset, 8);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(header);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            offset += 8;
            if (length > recordLength - offset) throw new InvalidDataException("Invalid key metadata attribute length.");
            if (type is 0 or 0x100 or 0x102 or 0x108 or 0x120 or 0x122 or 0x80000100)
            {
                if (!fields.TryAdd(type, (offset, (int)length))) throw new InvalidDataException("Duplicate key metadata attribute.");
            }
            offset += (int)length;
        }
        if (Integer(0) != 3 || Integer(0x100) != 0)
            throw new InvalidDataException("The metadata does not describe an RSA private-key handle.");
        var sign = Field(0x108);
        if (sign.Length != 1 || Read(sign.Offset, 1)[0] != 1) throw new CryptographicException("The token key is not enabled for signing.");
        uint reference = Integer(0x80000100);
        if (reference is 0 or >= 65535 or 0x2003 or 0x3F00 or 0x6F01) throw new InvalidDataException("Invalid token signing key reference.");
        byte[] id = Value(0x102, 1, 256);
        byte[] modulus = Unsigned(Value(0x120, 1, 512));
        byte[] exponent = Unsigned(Value(0x122, 1, 8));
        using var rsa = RSA.Create(new RSAParameters { Modulus = modulus, Exponent = exponent });
        if (rsa.KeySize is < 1024 or > 4096) throw new NotSupportedException("Unsupported token RSA key size.");
        return new((ushort)reference, id, rsa.ExportParameters(false));

        (int Offset, int Length) Field(uint type) => fields.TryGetValue(type, out var field) ? field : throw new InvalidDataException($"Missing public key metadata field 0x{type:X8}.");
        uint Integer(uint type)
        {
            var field = Field(type);
            if (field.Length != 4) throw new InvalidDataException("Invalid key metadata integer size.");
            return BinaryPrimitives.ReadUInt32LittleEndian(Read(field.Offset, 4));
        }
        byte[] Value(uint type, int minimum, int maximum)
        {
            var field = Field(type);
            if (field.Length < minimum || field.Length > maximum) throw new InvalidDataException("Invalid public key metadata value length.");
            return Read(field.Offset, field.Length);
        }
        byte[] Read(int offset, int length)
        {
            byte[] bytes = readPublicRange(offset, length) ?? throw new InvalidDataException("Missing public key metadata response.");
            if (bytes.Length != length) throw new InvalidDataException("Public key metadata response length mismatch.");
            return bytes;
        }
    }

    /// <summary>The caller must obtain all metadata in the same live card transaction as the certificate.</summary>
    public static ushort Resolve(X509Certificate2 certificate, ReadOnlySpan<byte> certificateObjectId, IReadOnlyList<Epass2003KeyMetadata> keys)
    {
        WindowsCertificates.EnsureSigningUsage(certificate);
        using var rsa = certificate.GetRSAPublicKey() ?? throw new NotSupportedException("The independent token provider requires RSA.");
        RSAParameters approved = rsa.ExportParameters(false);
        ushort? result = null;
        foreach (var key in keys)
        {
            if (!certificateObjectId.IsEmpty && !certificateObjectId.SequenceEqual(key.ObjectId)) continue;
            if (!approved.Modulus.AsSpan().SequenceEqual(key.PublicKey.Modulus) || !approved.Exponent.AsSpan().SequenceEqual(key.PublicKey.Exponent)) continue;
            if (result is not null) throw new CryptographicException("The certificate matches multiple token signing handles.");
            result = key.KeyReference;
        }
        return result ?? throw new CryptographicException("No unique token signing handle matches the certificate's public key and identifier.");
    }

    private static byte[] Unsigned(byte[] bytes)
    {
        int offset = 0;
        while (offset < bytes.Length - 1 && bytes[offset] == 0) offset++;
        if (bytes.AsSpan(offset).IndexOfAnyExcept((byte)0) < 0) throw new InvalidDataException("Invalid RSA public number.");
        return bytes[offset..];
    }
}
