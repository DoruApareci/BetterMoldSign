using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using BetterMoldSign.Core;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using PdfSharp.Pdf.IO;

public static class PdfChecks
{
    public static void Run()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=PDF self-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
        using var pdf = new PdfDocument();
        pdf.AddPage();
        using var input = new MemoryStream();
        pdf.Save(input, closeStream: false);
        var original = input.ToArray();
        var signed = PdfSigning.Sign(original, publicCertificate, key);
        Require(signed.AsSpan(0, original.Length).SequenceEqual(original), "PDF signing changed original bytes.");
        var cmsSignatures = VerifySignatures(signed, 1);
        CheckBinding(cmsSignatures[0], certificate);

        var pades = PdfSigning.Sign(signed, certificate, format: "PAdES");
        Require(pades.AsSpan(0, signed.Length).SequenceEqual(signed), "Incremental PDF signing changed existing signed bytes.");
        Require(Encoding.Latin1.GetString(pades).Contains("/ETSI.CAdES.detached", StringComparison.Ordinal), "PAdES SubFilter is missing.");
        var signatures = VerifySignatures(pades, 2);
        CheckBinding(signatures[1], certificate);
        Require(!signatures[1].SignerInfos[0].SignedAttributes.Cast<CryptographicAttributeObject>().Any(a => a.Oid.Value == "1.2.840.113549.1.9.5"), "PAdES has a forbidden signing-time attribute.");

        byte[]? timestampInput = null;
        Expect<CryptographicException>(() => PdfSigning.Sign(original, certificate, format: "PAdES-T", timestamp: signature =>
        {
            timestampInput = signature;
            return [1, 2, 3];
        }));
        Require(timestampInput is { Length: 256 }, "Timestamp callback did not receive the raw RSA signature.");
        Expect<NotSupportedException>(() => PdfSigning.Sign(original, certificate, format: "PAdES-T"));
        Expect<CryptographicException>(() => PdfSigning.Sign(original, publicCertificate));
        using var mismatchedKey = RSA.Create(2048);
        bool contactedTimestamp = false;
        Expect<CryptographicException>(() => PdfSigning.Sign(original, publicCertificate, mismatchedKey, "PAdES-T", _ =>
        {
            contactedTimestamp = true;
            return [];
        }));
        Require(!contactedTimestamp, "A provider key that does not match the signing certificate reached the timestamp service.");
        CheckVisibleGeometry(certificate);
        Console.WriteLine("PDF checks passed: CMS/PAdES byte ranges, certificate binding, tampering, incremental signatures, timestamp validation, external RSA key.");
    }

    private static void CheckVisibleGeometry(X509Certificate2 certificate)
    {
        var appearance = new PdfSignatureAppearanceOptions { X = 0.2, Y = 0.3, Width = 0.4, Height = 0.1 };
        foreach (int rotation in new[] { 0, 90, 180, 270 })
        {
            using var source = new PdfDocument();
            var page = source.AddPage();
            page.MediaBox = new PdfRectangle(new XRect(50, 70, 600, 800));
            page.CropBox = new PdfRectangle(new XRect(100, 120, 400, 600));
            page.Rotate = rotation;
            using var bytes = new MemoryStream();
            source.Save(bytes, closeStream: false);
            byte[] original = bytes.ToArray();
            byte[] signed = PdfSigning.Sign(original, certificate, appearance: appearance);
            Require(signed.AsSpan(0, original.Length).SequenceEqual(original), "Visible signing changed the original PDF bytes.");
            VerifySignatures(signed, 1);
            using var input = new MemoryStream(signed);
            using var result = PdfReader.Open(input, PdfDocumentOpenMode.Import);
            var widget = result.Pages[0].Elements.GetArray("/Annots")!.Elements.GetDictionary(0)!;
            var rectangle = widget.Elements.GetRectangle("/Rect")!;
            double[] expected = rotation switch
            {
                0 => [180, 480, 340, 540],
                90 => [340, 240, 380, 480],
                180 => [260, 300, 420, 360],
                _ => [220, 360, 260, 600]
            };
            Require(Near(rectangle.X1, expected[0]) && Near(rectangle.Y1, expected[1]) && Near(rectangle.X2, expected[2]) && Near(rectangle.Y2, expected[3]),
                $"Visible signature rectangle does not match cropped/rotated preview at {rotation} degrees: {rectangle}.");
            var form = widget.Elements.GetDictionary("/AP")!.Elements.GetDictionary("/N")!;
            var box = form.Elements.GetRectangle("/BBox")!;
            Require(Near(box.X1, 0) && Near(box.Y1, 0) && Near(box.X2, rectangle.Width) && Near(box.Y2, rectangle.Height), "Appearance form has the wrong local bounds.");
            var paintedRectangle = ReadPaintedBounds(form.Stream!.UnfilteredValue);
            Require(Near(paintedRectangle.X, 0) && Near(paintedRectangle.Y, 0) && Near(paintedRectangle.Width, rectangle.Width) && Near(paintedRectangle.Height, rectangle.Height),
                $"Visible appearance was not drawn inside its local bounds ({rotation} degrees): {paintedRectangle}");
            byte[] countersigned = PdfSigning.Sign(signed, certificate, appearance: appearance);
            Require(countersigned.AsSpan(0, signed.Length).SequenceEqual(signed), "Visible countersigning changed prior signed bytes.");
            VerifySignatures(countersigned, 2);
        }
    }

    private static bool Near(double value, double expected) => Math.Abs(value - expected) < 0.001;

    private static XRect ReadPaintedBounds(byte[] content)
    {
        var matrix = XMatrix.Identity;
        var saved = new Stack<XMatrix>();
        foreach (var op in ContentReader.ReadContent(content).OfType<COperator>())
        {
            if (op.Name == "q") saved.Push(matrix);
            else if (op.Name == "Q") matrix = saved.Pop();
            else if (op.Name == "cm")
            {
                double[] values = op.Operands.Cast<CNumber>().Select(n => n.DoubleValue).ToArray();
                matrix.Prepend(new XMatrix(values[0], values[1], values[2], values[3], values[4], values[5]));
            }
            else if (op.Name == "re")
            {
                double[] values = op.Operands.Cast<CNumber>().Select(n => n.DoubleValue).ToArray();
                XPoint[] corners = [new(values[0], values[1]), new(values[0] + values[2], values[1]), new(values[0], values[1] + values[3]), new(values[0] + values[2], values[1] + values[3])];
                matrix.Transform(corners);
                double minX = corners.Min(p => p.X), minY = corners.Min(p => p.Y);
                return new XRect(minX, minY, corners.Max(p => p.X) - minX, corners.Max(p => p.Y) - minY);
            }
        }
        throw new InvalidOperationException("Visible appearance has no painted background rectangle.");
    }

    private static List<SignedCms> VerifySignatures(byte[] document, int expected)
    {
        var text = Encoding.Latin1.GetString(document);
        var ranges = Regex.Matches(text, @"/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]", RegexOptions.CultureInvariant);
        Require(ranges.Count == expected, "Unexpected PDF signature count.");
        var signatures = new List<SignedCms>();
        foreach (Match range in ranges)
        {
            var values = Enumerable.Range(1, 4).Select(i => int.Parse(range.Groups[i].Value, CultureInfo.InvariantCulture)).ToArray();
            Require(values[0] == 0 && values[2] + values[3] <= document.Length, "PDF signature does not cover a complete revision.");
            if (signatures.Count == expected - 1)
                Require(values[2] + values[3] == document.Length, "Latest PDF signature does not cover the complete file.");
            Require(document[values[1]] == '<' && document[values[2] - 1] == '>', "PDF signature range excludes unexpected content.");
            var cmsHex = text.Substring(values[1] + 1, values[2] - values[1] - 2);
            var cmsBytes = Convert.FromHexString(cmsHex);
            var asn = new AsnReader(cmsBytes, AsnEncodingRules.BER);
            var encodedCms = asn.ReadEncodedValue().ToArray();
            var content = document.AsSpan(0, values[1]).ToArray().Concat(document.AsSpan(values[2], values[3]).ToArray()).ToArray();
            var cms = new SignedCms(new ContentInfo(content), detached: true);
            cms.Decode(encodedCms);
            cms.CheckSignature(verifySignatureOnly: true);
            signatures.Add(cms);
            content[0] ^= 1;
            var tampered = new SignedCms(new ContentInfo(content), detached: true);
            tampered.Decode(encodedCms);
            Expect<CryptographicException>(() => tampered.CheckSignature(verifySignatureOnly: true));
        }
        return signatures;
    }

    private static void CheckBinding(SignedCms cms, X509Certificate2 certificate)
    {
        var attribute = cms.SignerInfos[0].SignedAttributes.Cast<CryptographicAttributeObject>().Single(a => a.Oid.Value == "1.2.840.113549.1.9.16.2.47");
        var binding = new AsnReader(attribute.Values[0].RawData, AsnEncodingRules.DER).ReadSequence().ReadSequence().ReadSequence();
        Require(binding.ReadOctetString().AsSpan().SequenceEqual(SHA256.HashData(certificate.RawData)), "SigningCertificateV2 binds a different certificate.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
