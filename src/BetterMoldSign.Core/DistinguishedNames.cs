using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace BetterMoldSign.Core;

public static class DistinguishedNames
{
    public static string ToRfc2253(X500DistinguishedName name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var reader = new AsnReader(name.RawData, AsnEncodingRules.DER);
        AsnReader sequence = reader.ReadSequence();
        var rdns = new List<string>();
        while (sequence.HasData)
        {
            AsnReader rdn = sequence.ReadSetOf();
            var attributes = new List<string>();
            while (rdn.HasData)
            {
                AsnReader attribute = rdn.ReadSequence();
                string oid = attribute.ReadObjectIdentifier();
                ReadOnlyMemory<byte> encoded = attribute.ReadEncodedValue();
                attribute.ThrowIfNotEmpty();
                string? descriptor = oid switch
                {
                    "2.5.4.3" => "CN", "2.5.4.4" => "SN", "2.5.4.5" => "SERIALNUMBER",
                    "2.5.4.6" => "C", "2.5.4.7" => "L", "2.5.4.8" => "ST", "2.5.4.9" => "STREET",
                    "2.5.4.10" => "O", "2.5.4.11" => "OU", "2.5.4.12" => "TITLE", "2.5.4.42" => "GIVENNAME",
                    "0.9.2342.19200300.100.1.25" => "DC", "0.9.2342.19200300.100.1.1" => "UID",
                    _ => null
                };
                var valueReader = new AsnReader(encoded, AsnEncodingRules.DER);
                Asn1Tag tag = valueReader.PeekTag();
                bool directoryString = tag.TagClass == TagClass.Universal && !tag.IsConstructed &&
                    tag.TagValue is (int)UniversalTagNumber.UTF8String or (int)UniversalTagNumber.PrintableString or
                        (int)UniversalTagNumber.IA5String or (int)UniversalTagNumber.BMPString or
                        (int)UniversalTagNumber.T61String or (int)UniversalTagNumber.NumericString or (int)UniversalTagNumber.VisibleString;
                string value = descriptor is not null && directoryString
                    ? Escape(valueReader.ReadCharacterString((UniversalTagNumber)tag.TagValue))
                    : "#" + Convert.ToHexString(encoded.Span);
                attributes.Add((descriptor ?? oid) + "=" + value);
            }
            if (attributes.Count == 0) throw new AsnContentException("A distinguished-name RDN cannot be empty.");
            rdns.Add(string.Join('+', attributes));
        }
        reader.ThrowIfNotEmpty();
        rdns.Reverse();
        return string.Join(',', rdns);
    }

    private static string Escape(string value)
    {
        var escaped = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char character = value[i];
            if (character < ' ' || character == '\u007f')
                escaped.Append('\\').Append(((int)character).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            else
            {
                if (character is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=' ||
                    (character == ' ' && (i == 0 || i == value.Length - 1)) || (character == '#' && i == 0))
                    escaped.Append('\\');
                escaped.Append(character);
            }
        }
        return escaped.ToString();
    }
}
