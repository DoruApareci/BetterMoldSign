using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using BetterMoldSign.Core;

internal static class MPassCompatibilityChecks
{
    public static void Run()
    {
        byte[] challenge = CreateChallenge();
        string expected = Convert.ToBase64String(challenge);
        Check(challenge.Length == 20 && expected == "M7mRJ8wztO2fJrEat26OLRa8CXw=", "GUID challenge byte order");

        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=MPass synthetic signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        byte[] signature = XadesSigning.Sign(challenge, certificate, "SHA-1", "Embedded", "XAdES-BES", contentType: "Text");
        Check(PreValidateXades(signature, expected), "embedded challenge accepted");

        string staleChallenge = Convert.ToBase64String(SHA1.HashData(new Guid("10213243-5465-7687-98a9-bacbdcedfe0f").ToByteArray()));
        Check(!PreValidateXades(signature, staleChallenge), "stale challenge rejected");
        byte[] doubleEncoded = XadesSigning.Sign(Encoding.UTF8.GetBytes(expected), certificate, "SHA-1", "Embedded", "XAdES-BES", contentType: "Text");
        Check(!PreValidateXades(doubleEncoded, expected), "double Base64 rejected");

        string xml = Encoding.UTF8.GetString(signature);
        Check(!PreValidateXades(Encoding.UTF8.GetBytes("<SignatureHolder>" + xml + "</SignatureHolder>"), expected), "signature wrapper rejected");

        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        doc.LoadXml(xml);
        var signedXml = new SignedXml(doc);
        signedXml.LoadXml(doc.DocumentElement!);
        Check(signedXml.SignatureMethod == SignedXml.XmlDsigRSASHA1Url, "legacy RSA-SHA1 signature method");
        var embeddedCertificate = doc.GetElementsByTagName("X509Certificate", SignedXml.XmlDsigNamespaceUrl)[0]!;
        Check(Convert.FromBase64String(embeddedCertificate.InnerText).AsSpan().SequenceEqual(certificate.RawData), "embedded certificate DER");
        var certificateDigest = (XmlElement)doc.GetElementsByTagName("CertDigest", XadesSigning.XadesNamespace)[0]!;
        Check(certificateDigest.GetElementsByTagName("DigestValue", SignedXml.XmlDsigNamespaceUrl)[0]!.InnerText ==
            Convert.ToBase64String(SHA1.HashData(certificate.RawData)), "signed certificate digest binds that DER");
        var dataProperties = (XmlElement)doc.GetElementsByTagName("SignedDataObjectProperties", XadesSigning.XadesNamespace)[0]!;
        var dataFormat = (XmlElement)doc.GetElementsByTagName("DataObjectFormat", XadesSigning.XadesNamespace)[0]!;
        var fileReference = doc.GetElementsByTagName("Reference", SignedXml.XmlDsigNamespaceUrl)
            .OfType<XmlElement>().Single(element => element.GetAttribute("Id").StartsWith("SignedFile-Reference-", StringComparison.Ordinal));
        Check(!string.IsNullOrEmpty(dataProperties.GetAttribute("Id")), "MoldSign signed-data-object properties Id");
        Check(dataFormat.GetAttribute("ObjectReference") == fileReference.GetAttribute("Id"), "MoldSign data-object reference name");
        Check(!string.IsNullOrEmpty(dataFormat.GetElementsByTagName("Description", XadesSigning.XadesNamespace)[0]!.InnerText), "MoldSign data-object description");

        var payload = doc.GetElementsByTagName("Object", SignedXml.XmlDsigNamespaceUrl).OfType<XmlElement>().Single(e => e.HasAttribute("Encoding"));
        payload.InnerText = staleChallenge;
        Check(!PreValidateXades(Encoding.UTF8.GetBytes(doc.OuterXml), staleChallenge), "tampered payload digest rejected");
        payload.InnerText = expected;

        using RSA otherKey = RSA.Create(2048);
        var otherRequest = new CertificateRequest(request.SubjectName, otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var otherCertificate = otherRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        embeddedCertificate.InnerText = Convert.ToBase64String(otherCertificate.RawData);
        Check(!PreValidateXades(Encoding.UTF8.GetBytes(doc.OuterXml), expected), "certificate with the same subject and different key rejected");
        Console.WriteLine("MPass XAdES prevalidation checks passed.");
    }

    internal static byte[] CreateChallenge() => SHA1.HashData(new Guid("00112233-4455-6677-8899-aabbccddeeff").ToByteArray());

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("MPass compatibility check failed: " + message);
    }

    // Body copied verbatim from MPass src/Web/Controllers/MoldSignController.cs at 94a4167274f7ca2fe346554f53dfb91f9ed0af69.
    // Controller SHA-256: 40A6B1B83C2CE2C186C4B6A48C4F3FA9106F674CCA8D2889835BACE050AF1AD6.
    internal static bool PreValidateXades(byte[] signatureBytes, string expectedSignedData)
    {
        try
        {
            var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            using (var ms = new MemoryStream(signatureBytes))
            {
                using var reader = XmlReader.Create(ms, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                doc.Load(reader);
            }

            // No wrapper: the root itself must be the signature.
            var sig = doc.DocumentElement;
            if (sig is not { LocalName: "Signature", NamespaceURI: SignedXml.XmlDsigNamespaceUrl }) return false;

            // Verifies SignedInfo and every Reference digest
            var signedXml = new SignedXml(doc);
            signedXml.LoadXml(sig);
            if (!signedXml.CheckSignature()) return false;

            foreach (Reference reference in signedXml.SignedInfo!.References)
            {
                if (reference.Uri is not ['#', .. var id] || reference.TransformChain.Count != 0) continue;

                // Single throws if the Id appears on more than one Object -> caught -> false.
                var obj = sig.ChildNodes.OfType<XmlElement>().SingleOrDefault(e =>
                    e.LocalName == "Object" && e.NamespaceURI == SignedXml.XmlDsigNamespaceUrl && e.GetAttribute("Id") == id);
                if (obj is null || obj.ChildNodes.Cast<XmlNode>().Any(n => n.NodeType != XmlNodeType.Text)) continue;

                if (obj.InnerText.AsSpan().SequenceEqual(expectedSignedData)) return true;
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
