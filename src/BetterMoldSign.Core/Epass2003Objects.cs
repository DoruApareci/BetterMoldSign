using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Core;

public static class Epass2003Objects
{
    /// <summary>Decodes a public certificate object. The caller owns the returned certificate; ID alone is not a key binding.</summary>
    public static (X509Certificate2 Certificate, byte[]? Id) ParseCertificate(ReadOnlySpan<byte> record)
    {
        if (record.Length is <= 0 or > 1_048_576) throw new InvalidDataException("Invalid token object size.");
        uint? objectClass = null, certificateType = null;
        int valueOffset = -1, valueLength = 0, idOffset = -1, idLength = 0, count = 0;
        var seen = new HashSet<uint>();
        for (int offset = 0; offset < record.Length;)
        {
            if (++count > 256 || record.Length - offset < 8) throw new InvalidDataException("Truncated or excessive token attributes.");
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(record[offset..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(record[(offset + 4)..]);
            offset += 8;
            if (size > record.Length - offset) throw new InvalidDataException("Truncated token attribute value.");
            int length = (int)size;
            if (type is 0 or 0x80 or 0x102 or 0x11)
            {
                if (!seen.Add(type)) throw new InvalidDataException("Duplicate token certificate attribute.");
                if (type is 0 or 0x80)
                {
                    if (length != 4) throw new InvalidDataException($"Invalid token attribute integer size (type 0x{type:X8}, length {length}, offset {offset - 8}, object size {record.Length}).");
                    uint value = BinaryPrimitives.ReadUInt32LittleEndian(record[offset..]);
                    if (type == 0) objectClass = value; else certificateType = value;
                }
                else if (type == 0x102)
                {
                    if (length > 256) throw new InvalidDataException("Token certificate identifier is too large.");
                    idOffset = offset; idLength = length;
                }
                else { valueOffset = offset; valueLength = length; }
            }
            offset += length;
        }
        // Classify before copying CKA_VALUE: private/secret objects are never decoded as certificates.
        if (objectClass != 1 || certificateType != 0 || valueOffset < 0 || valueLength == 0)
            throw new InvalidDataException("Only X.509 public certificate objects are supported.");
        byte[] der = record.Slice(valueOffset, valueLength).ToArray();
        try
        {
            var reader = new AsnReader(der, AsnEncodingRules.DER);
            _ = reader.ReadSequence();
            reader.ThrowIfNotEmpty();
            var certificate = X509CertificateLoader.LoadCertificate(der);
            if (!certificate.RawData.AsSpan().SequenceEqual(der))
            {
                certificate.Dispose();
                throw new InvalidDataException("Certificate encoding was not preserved.");
            }
            return (certificate, idOffset < 0 ? null : record.Slice(idOffset, idLength).ToArray());
        }
        catch (Exception error) when (error is AsnContentException or CryptographicException)
        {
            throw new InvalidDataException("Token certificate value is not one complete DER certificate.", error);
        }
    }
}
