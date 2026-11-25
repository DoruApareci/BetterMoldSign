using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Annotations;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Signatures;

internal static class DocumentVerificationChecks
{
    public static void Run()
    {
        byte[] sample = DocumentTemplate.CreateLoremPdf();
        using (var parsed = PdfReader.Open(new MemoryStream(sample), PdfDocumentOpenMode.Import))
            Check(parsed.PageCount == 1, "The default preview template is not a readable one-page PDF.");
        var unsigned = DocumentVerification.VerifyPdf(sample);
        Check(unsigned.Parsed && !unsigned.IsValid && !unsigned.ModifiedAfterSigning && unsigned.Signatures.Count == 0 && unsigned.Errors.Count > 0,
            "An unsigned PDF was reported as signed, modified, or unreadable.");
        Check(!DocumentVerification.VerifyPdf([1, 2, 3]).Parsed && !DocumentVerification.VerifyPdf([]).Parsed,
            "Malformed or empty PDFs were accepted.");

        using RSA key = RSA.Create(2048);
        const string organization = "Synthetic Verification, Ltd.";
        var request = new CertificateRequest($"CN=Synthetic document verification,O=\"{organization}\"", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        byte[] signed = PdfSigning.Sign(sample, certificate);
        var verified = DocumentVerification.VerifyPdf(signed);
        Check(verified.Parsed && verified.IsValid && !verified.ModifiedAfterSigning && verified.Signatures.Count == 1 && verified.Signatures[0].IntegrityValid,
            "A synthetic CMS signature did not verify: " + string.Join("; ", verified.Errors));
        Check(verified.TrustEvaluation == "NotEvaluated" && verified.Signatures[0].CertificateSha256 == certificate.GetCertHashString(HashAlgorithmName.SHA256),
            "Integrity verification confused certificate identity with chain trust.");
        Check(verified.Signatures[0].CoversCurrentDocument, "The complete signed PDF was reported as uncovered.");
        Check(verified.Signatures[0].Organization == organization && verified.Signatures[0].SigningTime is not null,
            "Signer organization or reported signing time was lost.");

        byte[] countersigned = PdfSigning.Sign(signed, certificate, format: "PAdES");
        var multiple = DocumentVerification.VerifyPdf(countersigned);
        Check(multiple.IsValid && !multiple.ModifiedAfterSigning && multiple.Signatures.Count == 2 && multiple.Signatures.All(signature => signature.IntegrityValid)
            && multiple.Signatures.Count(signature => signature.CoversCurrentDocument) == 1,
            "Incremental signatures were not checked across both revisions: " + string.Join("; ", multiple.Errors));

        byte[] tampered = (byte[])signed.Clone();
        tampered[7] = tampered[7] == (byte)'6' ? (byte)'7' : (byte)'6';
        Check(!DocumentVerification.VerifyPdf(tampered).IsValid, "Changed signed bytes were accepted.");

        using (var input = new MemoryStream(signed))
        using (var document = PdfReader.Open(input, PdfDocumentOpenMode.Append))
        using (var output = new MemoryStream())
        {
            document.Info.Title = "Later unsigned metadata change";
            document.Save(output, closeStream: false);
            var changed = DocumentVerification.VerifyPdf(output.ToArray());
            Check(changed.Parsed && !changed.IsValid && changed.ModifiedAfterSigning,
                "A later unsigned revision was reported as fully signed or lost its modified-after-signing state.");
        }

        byte[] hiddenPadding = (byte[])signed.Clone();
        using (var document = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import))
        {
            var signature = document.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements.GetDictionary(0)!.Elements.GetDictionary("/V")!;
            long gapEnd = signature.Elements.GetArray("/ByteRange")!.Elements.GetLongInteger(2);
            Check(hiddenPadding[checked((int)gapEnd - 1)] == (byte)'>', "Synthetic signature did not use hexadecimal Contents.");
            hiddenPadding[checked((int)gapEnd - 2)] = (byte)'1';
        }
        Check(!DocumentVerification.VerifyPdf(hiddenPadding).IsValid, "Unsigned nonzero signature padding was accepted.");

        using (var document = PdfReader.Open(new MemoryStream(sample), PdfDocumentOpenMode.Append))
        using (var output = new MemoryStream())
        {
            var signer = new WrongCertificateBindingSigner(certificate);
            DigitalSignatureHandler.ForDocument(document, signer, new DigitalSignatureOptions { AppearanceHandler = new EmptyAppearance() });
            document.Save(output, closeStream: false);
            Check(signer.CmsVerified, "The invalid certificate-binding fixture did not have a valid CMS signature.");
            Check(!DocumentVerification.VerifyPdf(output.ToArray()).IsValid, "A valid CMS signature with the wrong ESS certificate binding was accepted.");
        }
        Console.WriteLine("Document verification checks passed: unsigned/malformed input, CMS/PAdES, incremental revisions, tampering, unsigned updates, padding and certificate binding.");
    }

    private sealed class EmptyAppearance : IAnnotationAppearanceHandler
    {
        public void DrawAppearance(XGraphics graphics, XRect rectangle) { }
    }

    private sealed class WrongCertificateBindingSigner(X509Certificate2 certificate) : IDigitalSigner, IDigitalSignerFormat
    {
        public bool CmsVerified { get; private set; }
        public string CertificateName => "Synthetic incorrect ESS binding";
        public PdfSignatureFormat Format => PdfSignatureFormat.Pades;
        public Task<int> GetSignatureSizeAsync() => Task.FromResult(32768);
        public Task<byte[]> GetSignatureAsync(Stream stream)
        {
            byte[] bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            var cms = new SignedCms(new ContentInfo(bytes), detached: true);
            var signer = new CmsSigner(certificate) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.EndCertOnly };
            var binding = new AsnWriter(AsnEncodingRules.DER);
            binding.PushSequence(); binding.PushSequence(); binding.PushSequence();
            binding.WriteOctetString(new byte[32]);
            binding.PopSequence(); binding.PopSequence(); binding.PopSequence();
            signer.SignedAttributes.Add(new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.47"), binding.Encode()));
            cms.ComputeSignature(signer);
            cms.CheckSignature(verifySignatureOnly: true);
            CmsVerified = true;
            return Task.FromResult(cms.Encode());
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Document verification check failed: " + message);
    }
}
