using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Core;

public static class CertificateSigningCapabilities
{
    public static (bool SupportsXades, bool HasMpassIdentity) Inspect(X509Certificate2 certificate)
    {
        using var rsa = certificate.GetRSAPublicKey();
        return (rsa is not null, HasMpassIdentity(certificate.SubjectName.RawData));
    }

    public static (bool SupportsXades, bool HasMpassIdentity) Inspect(CertificateModel certificate)
    {
        if (string.IsNullOrWhiteSpace(certificate.CertificateBase64)) return default;
        try
        {
            using var parsed = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certificate.CertificateBase64));
            return Inspect(parsed);
        }
        catch (FormatException) { return default; }
        catch (CryptographicException) { return default; }
    }

    internal static bool HasMpassIdentity(ReadOnlyMemory<byte> subjectDer)
    {
        try
        {
            var reader = new AsnReader(subjectDer, AsnEncodingRules.DER);
            AsnReader name = reader.ReadSequence();
            reader.ThrowIfNotEmpty();
            bool present = false;
            while (name.HasData)
            {
                AsnReader rdn = name.ReadSetOf();
                if (!rdn.HasData) return false;
                while (rdn.HasData)
                {
                    AsnReader attribute = rdn.ReadSequence();
                    string oid = attribute.ReadObjectIdentifier();
                    Asn1Tag tag = attribute.PeekTag();
                    if (oid == "2.5.4.5" && tag.TagClass == TagClass.Universal && !tag.IsConstructed &&
                        (UniversalTagNumber)tag.TagValue is UniversalTagNumber.UTF8String or UniversalTagNumber.PrintableString or
                            UniversalTagNumber.IA5String or UniversalTagNumber.BMPString or UniversalTagNumber.T61String or
                            UniversalTagNumber.NumericString or UniversalTagNumber.VisibleString)
                    {
                        string value = attribute.ReadCharacterString((UniversalTagNumber)tag.TagValue);
                        present |= !string.IsNullOrWhiteSpace(value);
                    }
                    else attribute.ReadEncodedValue();
                    attribute.ThrowIfNotEmpty();
                }
            }
            return present;
        }
        catch (AsnContentException) { return false; }
    }
}
