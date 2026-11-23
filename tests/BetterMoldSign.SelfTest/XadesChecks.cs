using System.Numerics;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using BetterMoldSign.Core;

internal static class XadesChecks
{
    public static void Run()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=XAdES Test,O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        byte[] serial = [0x80, 0xff, 0x01];
        using var issued = request.Create(request.SubjectName, X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1),
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1), serial);
        using var certificate = issued.CopyWithPrivateKey(rsa);
        byte[] data = Encoding.UTF8.GetBytes(new string('x', 120_000) + "șț<>\0");
        foreach (string mode in new[] { "Embedded", "Detached" })
        {
            byte[] result = XadesSigning.Sign(data, certificate, "SHA-256", mode, "XAdES-BES");
            var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            document.LoadXml(Encoding.UTF8.GetString(result));
            string signatureId = document.DocumentElement!.GetAttribute("Id");
            string signedInfoId = ((XmlElement)document.GetElementsByTagName("SignedInfo", SignedXml.XmlDsigNamespaceUrl)[0]!).GetAttribute("Id");
            Check(document.DocumentElement.LocalName == "Signature" && document.DocumentElement.NamespaceURI == SignedXml.XmlDsigNamespaceUrl &&
                Guid.TryParseExact(signatureId["Signature-".Length..], "D", out Guid id) && signedInfoId == "SignedInfo-" + id,
                "legacy SignedInfo identifier");
            var namespaces = new XmlNamespaceManager(document.NameTable);
            namespaces.AddNamespace("ds", SignedXml.XmlDsigNamespaceUrl);
            namespaces.AddNamespace("xades", XadesSigning.XadesNamespace);
            var signedXml = new SignedXml(document);
            signedXml.LoadXml(document.DocumentElement!);
            using var detachedData = new MemoryStream(data, writable: false);
            if (mode == "Detached")
            {
                // SignedXml does not fetch external resources; supply only this test's exact payload.
                var propertiesReference = (Reference)signedXml.SignedInfo!.References[0]!;
                var original = (Reference)signedXml.SignedInfo!.References[1]!;
                signedXml.SignedInfo.References.Clear();
                signedXml.AddReference(propertiesReference);
                signedXml.AddReference(new Reference(detachedData)
                {
                    Uri = original.Uri, Id = original.Id, DigestMethod = original.DigestMethod, DigestValue = original.DigestValue
                });
            }
            Check(signedXml.CheckSignature(certificate, verifySignatureOnly: true), mode + " signature verification");
            Check(document.SelectSingleNode("//ds:X509SerialNumber", namespaces)!.InnerText ==
                new BigInteger(serial, isUnsigned: true, isBigEndian: true).ToString(), "positive serial");
            Check(document.SelectSingleNode("//xades:CertDigest/ds:DigestValue", namespaces)!.InnerText ==
                Convert.ToBase64String(SHA256.HashData(certificate.RawData)), "certificate binding");
            if (mode == "Embedded")
            {
                var embedded = document.SelectSingleNode("//ds:Object[@Encoding='UTF-8']", namespaces)!;
                Check(Convert.FromBase64String(embedded.InnerText).SequenceEqual(data), "full payload beyond 100 KiB");
                embedded.InnerText = Convert.ToBase64String([1, 2, 3]);
                signedXml.LoadXml(document.DocumentElement!);
                Check(!signedXml.CheckSignature(certificate, true), "payload tampering rejected");
            }
        }
        CheckCoSigning(certificate, data);
        var legacyDocument = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        legacyDocument.LoadXml(Encoding.UTF8.GetString(XadesSigning.Sign(data, certificate, "SHA-1", "Embedded", "XAdES-BES")));
        var legacySignature = new SignedXml(legacyDocument);
        legacySignature.LoadXml(legacyDocument.DocumentElement!);
        Check(legacySignature.CheckSignature(certificate, true), "explicit legacy SHA-1 XML signature");
        byte[] externalKeyResult = XadesSigning.Sign(data, issued, "SHA256withRSA", "Embedded", "XAdES-BES", signingKey: rsa);
        var externalDocument = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        externalDocument.LoadXml(Encoding.UTF8.GetString(externalKeyResult));
        var externalSignature = new SignedXml(externalDocument);
        externalSignature.LoadXml(externalDocument.DocumentElement!);
        Check(externalSignature.CheckSignature(certificate, true), "external key signing");
        Check(rsa.SignData([1], HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).Length > 0, "external key ownership");
        try { XadesSigning.Sign(data, certificate, "SHA-256", "Embedded", "XAdES-T"); throw new Exception("timestamp downgrade accepted"); }
        catch (NotSupportedException) { }
        byte[]? timestampInput = null;
        try
        {
            XadesSigning.Sign(data, certificate, "SHA-256", "Embedded", "XAdES-T", timestampProvider: bytes =>
            {
                timestampInput = bytes;
                return [1, 2, 3];
            });
            throw new Exception("Invalid timestamp token accepted.");
        }
        catch (CryptographicException) { }
        Check(timestampInput is not null && Encoding.UTF8.GetString(timestampInput)
            .StartsWith("<SignatureValue xmlns=\"http://www.w3.org/2000/09/xmldsig#\" Id=\"", StringComparison.Ordinal), "canonical timestamp input includes namespace and Id");
        CheckTimestampTransport();
        CheckTimestampCryptography();
        Console.WriteLine("XAdES checks passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("XAdES check failed: " + message);
    }

    private static void CheckCoSigning(X509Certificate2 firstCertificate, byte[] payload)
    {
        using RSA secondKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=Second Signer,O=Test", secondKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var secondCertificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        byte[] first = XadesSigning.Sign(payload, firstCertificate, "SHA-256", "Embedded", "XAdES-BES");
        byte[] second = XadesSigning.Sign(first, secondCertificate, "SHA-256", "Embedded", "XAdES-BES", contentType: "XAdES");
        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        document.LoadXml(Encoding.UTF8.GetString(second));
        Check(document.DocumentElement!.Name == "SignatureHolder", "co-signature holder");
        XmlNodeList signatures = document.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl);
        Check(signatures.Count == 2, "two separate signatures");
        foreach (int index in new[] { 0, 1 })
        {
            var signature = new SignedXml(document);
            signature.LoadXml((XmlElement)signatures[index]!);
            Check(signature.CheckSignature(index == 0 ? firstCertificate : secondCertificate, true), "independent co-signature verification");
        }
        byte[] third = XadesSigning.Sign(second, firstCertificate, "SHA-256", "Embedded", "XAdES-BES", contentType: "XAdES");
        document.LoadXml(Encoding.UTF8.GetString(third));
        Check(document.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl).Count == 3, "co-sign existing holder");
        signatures = document.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl);
        foreach (int index in new[] { 0, 1, 2 })
        {
            var signature = new SignedXml(document);
            signature.LoadXml((XmlElement)signatures[index]!);
            Check(signature.CheckSignature(index == 1 ? secondCertificate : firstCertificate, true), "serialized holder signatures verify");
        }
        var namespaces = new XmlNamespaceManager(document.NameTable);
        namespaces.AddNamespace("ds", SignedXml.XmlDsigNamespaceUrl);
        document.LoadXml(Encoding.UTF8.GetString(first));
        var unused = document.CreateElement("Object", SignedXml.XmlDsigNamespaceUrl);
        unused.SetAttribute("Id", "unused-payload");
        unused.SetAttribute("Encoding", "UTF-8");
        unused.InnerText = "AQID";
        document.DocumentElement!.InsertBefore(unused, document.SelectSingleNode("//ds:Object[@Encoding='UTF-8']", namespaces));
        byte[] withUnusedObject = XadesSigning.Sign(Encoding.UTF8.GetBytes(document.OuterXml), secondCertificate, "SHA-256", "Embedded", "XAdES-BES", contentType: "XAdES");
        document.LoadXml(Encoding.UTF8.GetString(withUnusedObject));
        XmlNode newPayload = document.SelectSingleNode("/SignatureHolder/ds:Signature[2]/ds:Object[@Encoding='UTF-8']", namespaces)!;
        Check(Convert.FromBase64String(newPayload.InnerText).SequenceEqual(payload), "co-sign selects authenticated object rather than first data object");
        var mismatch = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        mismatch.LoadXml("<SignatureHolder/>");
        foreach (byte[] signed in new[] { first, XadesSigning.Sign([7, 8, 9], secondCertificate, "SHA-256", "Embedded", "XAdES-BES") })
        {
            var part = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            part.LoadXml(Encoding.UTF8.GetString(signed));
            mismatch.DocumentElement!.AppendChild(mismatch.ImportNode(part.DocumentElement!, true));
        }
        try
        {
            XadesSigning.Sign(Encoding.UTF8.GetBytes(mismatch.OuterXml), secondCertificate, "SHA-256", "Embedded", "XAdES-BES", contentType: "XAdES");
            throw new Exception("Different authenticated payloads accepted.");
        }
        catch (ArgumentException) { }
        foreach (string mutation in new[] { "tamper", "duplicate", "external", "transform", "unsigned", "xpointer" })
        {
            document.LoadXml(Encoding.UTF8.GetString(first));
            switch (mutation)
            {
                case "tamper": document.SelectSingleNode("//ds:Object[@Encoding='UTF-8']", namespaces)!.InnerText = "AQID"; break;
                case "duplicate":
                    var clone = document.SelectSingleNode("//ds:Object[@Encoding='UTF-8']", namespaces)!.CloneNode(true);
                    document.DocumentElement!.AppendChild(clone);
                    break;
                case "external": ((XmlElement)document.SelectSingleNode("//ds:Reference[2]", namespaces)!).SetAttribute("URI", "https://example.invalid/payload"); break;
                case "transform":
                    XmlElement transforms = document.CreateElement("Transforms", SignedXml.XmlDsigNamespaceUrl);
                    XmlElement transform = document.CreateElement("Transform", SignedXml.XmlDsigNamespaceUrl);
                    transform.SetAttribute("Algorithm", SignedXml.XmlDsigEnvelopedSignatureTransformUrl);
                    transforms.AppendChild(transform);
                    document.SelectSingleNode("//ds:Reference[2]", namespaces)!.PrependChild(transforms);
                    break;
                case "unsigned":
                    var extra = document.CreateElement("Object", SignedXml.XmlDsigNamespaceUrl);
                    extra.SetAttribute("Id", "unsigned-payload");
                    extra.InnerText = "AQID";
                    document.DocumentElement!.PrependChild(extra);
                    ((XmlElement)document.SelectSingleNode("//ds:Reference[2]", namespaces)!).SetAttribute("URI", "#unsigned-payload");
                    break;
                case "xpointer":
                    string actualId = ((XmlElement)document.SelectSingleNode("//ds:Object[@Encoding='UTF-8']", namespaces)!).GetAttribute("Id");
                    string alias = "xpointer(id('" + actualId + "'))";
                    var fake = document.CreateElement("Object", SignedXml.XmlDsigNamespaceUrl);
                    fake.SetAttribute("Id", alias);
                    fake.InnerText = "AQID";
                    document.DocumentElement!.AppendChild(fake);
                    ((XmlElement)document.SelectSingleNode("//ds:Reference[2]", namespaces)!).SetAttribute("URI", "#" + alias);
                    break;
            }
            try
            {
                XadesSigning.Sign(Encoding.UTF8.GetBytes(document.OuterXml), secondCertificate, "SHA-256", "Embedded", "XAdES-BES", contentType: "XAdES");
                throw new Exception("Unsafe co-signature input accepted: " + mutation);
            }
            catch (Exception exception) when (exception is ArgumentException or CryptographicException or XmlException) { }
        }
        byte[] dtd = Encoding.UTF8.GetBytes("<!DOCTYPE Signature [<!ENTITY test 'x'>]><Signature>&test;</Signature>");
        try { XadesSigning.Sign(dtd, secondCertificate, "SHA-256", "Embedded", "XAdES-BES", contentType: "XAdES"); throw new Exception("DTD accepted."); }
        catch (XmlException) { }
        byte[] deep = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<n>", 66)) + string.Concat(Enumerable.Repeat("</n>", 66)));
        try { XadesSigning.Sign(deep, secondCertificate, "SHA-256", "Embedded", "XAdES-BES", contentType: "XAdES"); throw new Exception("Deep XML accepted."); }
        catch (ArgumentException) { }
    }

    private static void CheckTimestampTransport()
    {
        foreach (bool oversized in new[] { false, true })
        {
            using var httpClient = new HttpClient(new TimestampHandler(oversized));
            var client = new Rfc3161TimestampClient(httpClient, new Uri("https://timestamp.invalid/"));
            try { client.GetTimestamp([1, 2, 3]); throw new Exception("Invalid timestamp response accepted."); }
            catch (CryptographicException) { }
        }
    }

    private static void CheckTimestampCryptography()
    {
        using RSA rsa = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=Synthetic TSA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.8") }, critical: true));
        certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        using var tsa = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        byte[] data = [4, 5, 6];
        var request = Rfc3161TimestampRequest.CreateFromData(data, HashAlgorithmName.SHA256, nonce: new byte[] { 1, 2, 3 }, requestSignerCertificates: true);
        byte[] tokenBytes = CreateTimestampToken(request, tsa);
        Check(Rfc3161TimestampToken.TryDecode(tokenBytes, out var token, out int consumed) && consumed == tokenBytes.Length, "synthetic timestamp decode");
        Check(token!.VerifySignatureForData(data, out var signer), "timestamp signature, ESS certificate binding and EKU");
        signer?.Dispose();
        Check(!token.VerifySignatureForData([4, 5, 7], out _), "timestamp wrong imprint rejected");
        var response = new AsnWriter(AsnEncodingRules.DER);
        response.PushSequence();
        response.PushSequence();
        response.WriteInteger(0);
        response.PopSequence();
        response.WriteEncodedValue(tokenBytes);
        response.PopSequence();
        byte[] responseBytes = response.Encode();
        _ = request.ProcessResponse(responseBytes, out int responseConsumed);
        Check(responseConsumed == responseBytes.Length, "timestamp matching nonce response");
        var wrongNonce = Rfc3161TimestampRequest.CreateFromData(data, HashAlgorithmName.SHA256, nonce: new byte[] { 3, 2, 1 }, requestSignerCertificates: true);
        try { wrongNonce.ProcessResponse(responseBytes, out _); throw new Exception("Timestamp wrong nonce accepted."); }
        catch (CryptographicException) { }
        try { Rfc3161TimestampClient.ValidateToken(tokenBytes, data); throw new Exception("Untrusted timestamp signer accepted."); }
        catch (CryptographicException exception)
        {
            Check(exception.Message.Contains("not trusted", StringComparison.Ordinal), "valid synthetic TSA reaches chain trust rejection");
        }
        tokenBytes[^1] ^= 1;
        Check(!Rfc3161TimestampToken.TryDecode(tokenBytes, out var altered, out _) || !altered.VerifySignatureForData(data, out _), "timestamp tampered CMS signature rejected");
    }

    private static byte[] CreateTimestampToken(Rfc3161TimestampRequest request, X509Certificate2 tsa)
    {
        var info = new Rfc3161TimestampTokenInfo(new Oid("1.2.3.4"), request.HashAlgorithmId,
            request.GetMessageHash(), new byte[] { 1 }, DateTimeOffset.UtcNow, nonce: request.GetNonce());
        var cms = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), info.Encode()), detached: false);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, tsa)
        {
            IncludeOption = X509IncludeOption.EndCertOnly,
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1")
        };
        var binding = new AsnWriter(AsnEncodingRules.DER);
        binding.PushSequence();
        binding.PushSequence();
        binding.PushSequence();
        binding.WriteOctetString(SHA256.HashData(tsa.RawData));
        binding.PopSequence();
        binding.PopSequence();
        binding.PopSequence();
        signer.SignedAttributes.Add(new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.47"), binding.Encode()));
        cms.ComputeSignature(signer, silent: true);
        return cms.Encode();
    }

    private sealed class TimestampHandler(bool oversized) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Check(request.Content!.Headers.ContentType!.MediaType == "application/timestamp-query", "timestamp query media type");
            byte[] body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Check(System.Security.Cryptography.Pkcs.Rfc3161TimestampRequest.TryDecode(body, out var decoded, out int consumed) &&
                consumed == body.Length && decoded.GetNonce() is not null && decoded.RequestSignerCertificate, "timestamp request nonce and signer certificate");
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(oversized ? new byte[1_048_577] : [1, 2, 3])
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/timestamp-reply");
            return response;
        }
    }
}
