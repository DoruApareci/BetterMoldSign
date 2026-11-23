using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using BetterMoldSign.Core;
using PdfSharp.Pdf;

internal static class LiveTimestampChecks
{
    // Explicit opt-in: only synthetic document signatures are sent to the deployed TSA.
    public static void Run()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=BetterMoldSign synthetic integration test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(25) };
        var tsa = new Rfc3161TimestampClient(http, new Uri("http://tsp.pki.gov.md/moldsign2/"));
        byte[] xml = XadesSigning.Sign(Encoding.UTF8.GetBytes("Synthetic integration test; no user document."), certificate,
            "SHA-256", "Embedded", "XAdES-T", timestampProvider: tsa.GetTimestamp);
        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        document.LoadXml(Encoding.UTF8.GetString(xml));
        var signedXml = new SignedXml(document);
        signedXml.LoadXml(document.DocumentElement!);
        Check(signedXml.CheckSignature(certificate, verifySignatureOnly: true), "XAdES signature");
        var value = document.GetElementsByTagName("SignatureValue", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var canonicalization = new XmlDsigC14NTransform();
        canonicalization.LoadInput(value.SelectNodes(". | .//@* | .//node()")!);
        using var canonical = (Stream)canonicalization.GetOutput(typeof(Stream));
        using var canonicalBytes = new MemoryStream();
        canonical.CopyTo(canonicalBytes);
        byte[] xmlStamp = Convert.FromBase64String(document.GetElementsByTagName("EncapsulatedTimeStamp", XadesSigning.XadesNamespace)[0]!.InnerText);
        Rfc3161TimestampClient.ValidateToken(xmlStamp, canonicalBytes.ToArray());
        var timeStampElement = (XmlElement)document.GetElementsByTagName("EncapsulatedTimeStamp", XadesSigning.XadesNamespace)[0]!;
        Check(timeStampElement.GetAttribute("Encoding") == "http://uri.etsi.org/01903/v1.2.2#DER", "MoldSign timestamp DER encoding");
        using var pdf = new PdfDocument();
        pdf.AddPage();
        using var original = new MemoryStream();
        pdf.Save(original, closeStream: false);
        byte[] signedPdf = PdfSigning.Sign(original.ToArray(), certificate, format: "PAdES-T", timestamp: tsa.GetTimestamp);
        string pdfText = Encoding.Latin1.GetString(signedPdf);
        var ranges = Regex.Match(pdfText, @"/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]");
        Check(ranges.Success, "PDF byte ranges");
        int[] offsets = ranges.Groups.Cast<Group>().Skip(1).Select(g => int.Parse(g.Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        byte[] content = signedPdf.AsSpan(offsets[0], offsets[1]).ToArray().Concat(signedPdf.AsSpan(offsets[2], offsets[3]).ToArray()).ToArray();
        string signatureHex = Encoding.Latin1.GetString(signedPdf.AsSpan(offsets[1] + 1, offsets[2] - offsets[1] - 2)).Trim();
        var cms = new SignedCms(new ContentInfo(content), detached: true);
        cms.Decode(Convert.FromHexString(signatureHex));
        cms.CheckSignature(verifySignatureOnly: true);
        var signer = cms.SignerInfos[0];
        var pdfStamp = signer.UnsignedAttributes.Cast<CryptographicAttributeObject>().Single(a => a.Oid.Value == "1.2.840.113549.1.9.16.2.14").Values[0].RawData;
        Rfc3161TimestampClient.ValidateToken(pdfStamp, signer.GetSignature());
        Check(pdfText.Contains("/ETSI.CAdES.detached", StringComparison.Ordinal), "PAdES subfilter");
        string output = Path.GetFullPath("artifacts/live-timestamp-signing");
        Directory.CreateDirectory(output);
        File.WriteAllBytes(Path.Combine(output, "synthetic-xades-t.xml"), xml);
        File.WriteAllBytes(Path.Combine(output, "synthetic-pades-t.pdf"), signedPdf);
        File.WriteAllBytes(Path.Combine(output, "synthetic-signer.cer"), certificate.RawData);
        Console.WriteLine("Live XAdES-T and PAdES-T passed: document signatures, RFC3161 binding, TSA trust and online revocation.");
        Console.WriteLine("Synthetic outputs: " + output);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Live timestamp check failed: " + message);
    }
}
