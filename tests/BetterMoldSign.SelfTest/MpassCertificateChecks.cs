using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class MpassCertificateChecks
{
    private const string SerialNumberOid = "2.5.4.5";
    private const string CommonNameOid = "2.5.4.3";

    public static void Run()
    {
        var compoundSubject = Name([("2.5.4.10", "Synthetic test")], [(CommonNameOid, "Test"), (SerialNumberOid, "TEST-ID")]);
        var withoutIdentity = Name([(CommonNameOid, "SERIALNUMBER=TEST-ID")]);
        using var rsa = RSA.Create(2048);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var supported = Issue(new CertificateRequest(compoundSubject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        using var noIdentity = Issue(new CertificateRequest(withoutIdentity, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        using var unsupported = Issue(new CertificateRequest(compoundSubject, ecdsa, HashAlgorithmName.SHA256));

        Check(CertificateSigningCapabilities.Inspect(supported) == (true, true), "RSA with a compound subject");
        Check(CertificateSigningCapabilities.Inspect(noIdentity) == (true, false), "only the subject attribute OID identifies SERIALNUMBER");
        Check(CertificateSigningCapabilities.Inspect(unsupported) == (false, true), "ECDSA with an identity attribute");
        Check(CertificateSigningCapabilities.Inspect(new CertificateModel { CertificateBase64 = Convert.ToBase64String(supported.RawData) }) == (true, true),
            "inspect the DTO public DER");
        Check(CertificateSigningCapabilities.Inspect(new CertificateModel { SubjectDN = "SERIALNUMBER=TEST-ID" }) == (false, false),
            "DTO without public DER");
        Check(CertificateSigningCapabilities.Inspect(new CertificateModel { CertificateBase64 = "!" }) == (false, false), "invalid Base64");
        Check(CertificateSigningCapabilities.Inspect(new CertificateModel { CertificateBase64 = "AAAA" }) == (false, false), "invalid certificate DER");

        Check(!CertificateSigningCapabilities.HasMpassIdentity(Name([(SerialNumberOid, "")], [(SerialNumberOid, "  ")]).RawData),
            "empty and whitespace entries");
        Check(CertificateSigningCapabilities.HasMpassIdentity(Name([(SerialNumberOid, "  ")], [(SerialNumberOid, "TEST-ID")]).RawData),
            "duplicate entries report whether any text value is present");
        byte[] invalid = Name([(SerialNumberOid, "X")]).RawData;
        invalid[^1] = 0xff;
        Check(!CertificateSigningCapabilities.HasMpassIdentity(invalid), "invalid UTF-8 in DER");
        Check(!CertificateSigningCapabilities.HasMpassIdentity(new byte[] { 0x30, 0x01 }), "truncated DER");
        Check(!CertificateSigningCapabilities.HasMpassIdentity(new byte[] { 0x30, 0x02, 0x31, 0x00 }), "empty RDN");
        Console.WriteLine("MPass certificate capability checks passed.");
    }

    private static X509Certificate2 Issue(CertificateRequest request) =>
        request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

    private static X500DistinguishedName Name(params (string Oid, string Value)[][] rdns)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            foreach (var attributes in rdns)
            {
                using var rdn = writer.PushSetOf();
                foreach (var (oid, value) in attributes)
                {
                    using var attribute = writer.PushSequence();
                    writer.WriteObjectIdentifier(oid);
                    writer.WriteCharacterString(UniversalTagNumber.UTF8String, value);
                }
            }
        }
        return new X500DistinguishedName(writer.Encode());
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException("MPass certificate capability check failed for " + scenario + ".");
    }
}
