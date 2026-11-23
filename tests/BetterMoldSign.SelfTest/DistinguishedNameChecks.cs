using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class DistinguishedNameChecks
{
    public static void Run()
    {
        var simple = Name([("2.5.4.6", "MD")], [("2.5.4.10", "Instituție publică")], [("2.5.4.3", "Ștefan Țurcan")]);
        Check(DistinguishedNames.ToRfc2253(simple) == "CN=Ștefan Țurcan,O=Instituție publică,C=MD", "UTF8 and comma separators");
        Check(DistinguishedNames.ToRfc2253(Name([("2.5.4.3", "Comma,plus+quote\"slash\\equals=<>;")])) ==
            "CN=Comma\\,plus\\+quote\\\"slash\\\\equals\\=\\<\\>\\;", "special character escaping");
        Check(DistinguishedNames.ToRfc2253(Name([("2.5.4.3", " leading trailing ")])) == "CN=\\ leading trailing\\ ", "boundary spaces");
        Check(DistinguishedNames.ToRfc2253(Name([("2.5.4.3", "#hash\0\n")])) == "CN=\\#hash\\00\\0A", "leading hash and controls");
        string multivalued = DistinguishedNames.ToRfc2253(Name([("2.5.4.10", "Org")], [("2.5.4.3", "Name"), ("2.5.4.11", "Unit")]));
        Check(multivalued.EndsWith(",O=Org", StringComparison.Ordinal) &&
            multivalued[..multivalued.IndexOf(',')].Split('+').Order().SequenceEqual(new[] { "CN=Name", "OU=Unit" }), "multivalued RDN");
        string numeric = DistinguishedNames.ToRfc2253(Name([("2.5.4.97", "VATMD-123")], [("1.2.3.4", "Unknown")]));
        Check(numeric == "1.2.3.4=#0C07556E6B6E6F776E,2.5.4.97=#0C095641544D442D313233", "numeric OIDs preserve DER values");
        Check(DistinguishedNames.ToRfc2253(new X500DistinguishedName(new byte[] { 0x30, 0 })) == "", "empty DN");
        var reparsed = new X500DistinguishedName(DistinguishedNames.ToRfc2253(simple));
        Check(DistinguishedNames.ToRfc2253(reparsed) == DistinguishedNames.ToRfc2253(simple), "plain Unicode semantic roundtrip");
        Check(DistinguishedNames.ToRfc2253(new X500DistinguishedName(multivalued)) == multivalued, "multivalued semantic roundtrip");
        Check(simple.RawData.SequenceEqual(Name([("2.5.4.6", "MD")], [("2.5.4.10", "Instituție publică")], [("2.5.4.3", "Ștefan Țurcan")]).RawData), "original DER unchanged");
        Console.WriteLine("Distinguished-name checks passed.");
    }

    private static X500DistinguishedName Name(params (string Oid, string Value)[][] rdns)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.PushSequence();
        foreach (var rdn in rdns)
        {
            writer.PushSetOf();
            foreach (var attribute in rdn)
            {
                writer.PushSequence();
                writer.WriteObjectIdentifier(attribute.Oid);
                writer.WriteCharacterString(UniversalTagNumber.UTF8String, attribute.Value);
                writer.PopSequence();
            }
            writer.PopSetOf();
        }
        writer.PopSequence();
        return new X500DistinguishedName(writer.Encode());
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Distinguished-name check failed: " + message);
    }
}
