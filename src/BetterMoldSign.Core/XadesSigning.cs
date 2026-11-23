using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;

namespace BetterMoldSign.Core;

public static class XadesSigning
{
    public const string XadesNamespace = "http://uri.etsi.org/01903/v1.3.2#";
    private const string Ds = SignedXml.XmlDsigNamespaceUrl;

    public static byte[] Sign(byte[] data, X509Certificate2 certificate, string algorithm,
        string signatureType, string signFormat, string? signatureReference = null, string? contentType = null,
        RSA? signingKey = null, Func<byte[], byte[]>? timestampProvider = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(certificate);
        if (!string.IsNullOrEmpty(signatureReference))
            throw new NotSupportedException("XAdES countersignatures are not implemented.");
        if (string.Equals(contentType, "XAdES", StringComparison.OrdinalIgnoreCase))
            return CoSign(data, certificate, algorithm, signatureType, signFormat, signingKey, timestampProvider);
        bool timestamped = string.Equals(signFormat, "XAdES-T", StringComparison.OrdinalIgnoreCase);
        if (!timestamped && !string.Equals(signFormat, "XAdES", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(signFormat, "XAdES-BES", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Only XAdES-BES and XAdES-T are implemented.");
        if (timestamped && timestampProvider is null)
            throw new NotSupportedException("XAdES-T requires a configured trusted timestamp service.");
        bool embedded = string.Equals(signatureType, "Embedded", StringComparison.OrdinalIgnoreCase);
        if (!embedded && !string.IsNullOrEmpty(signatureType) && !string.Equals(signatureType, "Detached", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("signatureType must be Embedded or Detached.", nameof(signatureType));
        var hash = algorithm?.ToUpperInvariant() switch
        {
            "SHA-256" or "SHA256" or "SHA256WITHRSA" => HashAlgorithmName.SHA256,
            "SHA-1" or "SHA1" or "SHA1WITHRSA" => HashAlgorithmName.SHA1,
            _ => throw new ArgumentException("XAdES supports SHA-256 or SHA-1 with RSA.", nameof(algorithm))
        };
        using RSA? certificateKey = signingKey is null ? certificate.GetRSAPrivateKey() : null;
        RSA rsa = signingKey ?? certificateKey ?? throw new NotSupportedException("XAdES currently requires an RSA signing certificate.");
        string digestMethod = hash == HashAlgorithmName.SHA256 ? SignedXml.XmlDsigSHA256Url : SignedXml.XmlDsigSHA1Url;
        string suffix = Guid.NewGuid().ToString("D");
        string signatureId = "Signature-" + suffix;
        string propertiesId = "SignedProperties-" + suffix;
        string objectId = "FileObject-" + suffix;
        string fileReferenceId = "SignedFile-Reference-" + suffix;

        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        XmlElement qualifyingProperties = document.CreateElement("xades", "QualifyingProperties", XadesNamespace);
        qualifyingProperties.SetAttribute("xmlns", Ds);
        qualifyingProperties.SetAttribute("xmlns:xades", XadesNamespace);
        qualifyingProperties.SetAttribute("xmlns:ds", Ds);
        qualifyingProperties.SetAttribute("Target", "#" + signatureId);
        document.AppendChild(qualifyingProperties);
        XmlElement properties = Append(qualifyingProperties, "SignedProperties");
        properties.SetAttribute("Id", propertiesId);
        XmlElement signatureProperties = Append(properties, "SignedSignatureProperties");
        Append(signatureProperties, "SigningTime", XmlConvert.ToString(DateTime.UtcNow, XmlDateTimeSerializationMode.Utc));
        XmlElement certId = Append(Append(signatureProperties, "SigningCertificate"), "Cert");
        XmlElement certDigest = Append(certId, "CertDigest");
        XmlElement digest = Append(certDigest, "DigestMethod", ns: Ds, prefix: "ds");
        digest.SetAttribute("Algorithm", digestMethod);
        Append(certDigest, "DigestValue", Convert.ToBase64String(Hash(certificate.RawData, hash)), Ds, "ds");
        XmlElement issuer = Append(certId, "IssuerSerial");
        Append(issuer, "X509IssuerName", DistinguishedNames.ToRfc2253(certificate.IssuerName), Ds, "ds");
        byte[] serial = certificate.GetSerialNumber();
        Append(issuer, "X509SerialNumber", new BigInteger(serial, isUnsigned: true, isBigEndian: false)
            .ToString(CultureInfo.InvariantCulture), Ds, "ds");
        XmlElement dataProperties = Append(properties, "SignedDataObjectProperties");
        dataProperties.SetAttribute("Id", "SignedDataObjectProperties-" + suffix);
        XmlElement format = Append(dataProperties, "DataObjectFormat");
        // MoldSign's IAIK profile emits the reference name without the URI fragment marker.
        // Keep this legacy form until MPass's PhysicalVerify accepts the standard fragment URI.
        format.SetAttribute("ObjectReference", fileReferenceId);
        Append(format, "Description", "signData_src.tmp");
        Append(format, "MimeType", "application/octet-stream");

        var signedXml = new PropertiesSignedXml(properties) { SigningKey = rsa };
        signedXml.Signature.Id = signatureId;
        signedXml.SignedInfo!.Id = "SignedInfo-" + suffix;
        signedXml.SignedInfo.CanonicalizationMethod = embedded ? SignedXml.XmlDsigC14NWithCommentsTransformUrl : SignedXml.XmlDsigC14NTransformUrl;
        signedXml.SignedInfo.SignatureMethod = hash == HashAlgorithmName.SHA256 ? SignedXml.XmlDsigRSASHA256Url : SignedXml.XmlDsigRSASHA1Url;
        var keyInfo = new KeyInfo { Id = "KeyInfo-" + suffix };
        keyInfo.AddClause(new KeyInfoX509Data(certificate));
        signedXml.KeyInfo = keyInfo;
        var propertiesObject = new DataObject { Data = document.ChildNodes };
        signedXml.AddObject(propertiesObject);
        signedXml.AddReference(new Reference("#" + propertiesId)
        {
            Type = "http://uri.etsi.org/01903#SignedProperties", DigestMethod = digestMethod,
            Id = "SignedProperties-Reference-" + suffix
        });
        using var detachedData = new MemoryStream(data, writable: false);
        if (embedded)
        {
            var payload = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            XmlElement wrapper = payload.CreateElement("Payload");
            payload.AppendChild(wrapper);
            wrapper.AppendChild(payload.CreateTextNode(Convert.ToBase64String(data)));
            signedXml.AddObject(new DataObject { Id = objectId, Encoding = "UTF-8", Data = wrapper.ChildNodes });
            signedXml.AddReference(new Reference("#" + objectId) { Id = fileReferenceId, DigestMethod = digestMethod });
        }
        else
        {
            signedXml.AddReference(new Reference(detachedData) { Uri = "file:/document", Id = fileReferenceId, DigestMethod = digestMethod });
        }
        signedXml.ComputeSignature();
        XmlElement result = signedXml.GetXml();
        ((XmlElement)result.GetElementsByTagName("SignatureValue", Ds)[0]!).SetAttribute("Id", "SignatureValue-" + suffix);
        if (timestamped)
        {
            // Canonicalize in final document context, including inherited namespace declarations.
            var finalDocument = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            finalDocument.LoadXml(result.OuterXml);
            XmlElement signatureValue = (XmlElement)finalDocument.GetElementsByTagName("SignatureValue", Ds)[0]!;
            var canonicalization = new XmlDsigC14NTransform();
            canonicalization.LoadInput(signatureValue.SelectNodes(". | .//@* | .//node()")!);
            using var canonicalStream = (Stream)canonicalization.GetOutput(typeof(Stream));
            using var canonicalBytes = new MemoryStream();
            canonicalStream.CopyTo(canonicalBytes);
            byte[] token = timestampProvider!(canonicalBytes.ToArray());
            Rfc3161TimestampClient.ValidateToken(token, canonicalBytes.ToArray());
            XmlElement qp = (XmlElement)finalDocument.GetElementsByTagName("QualifyingProperties", XadesNamespace)[0]!;
            XmlElement unsigned = Append(qp, "UnsignedProperties");
            XmlElement unsignedSignature = Append(unsigned, "UnsignedSignatureProperties");
            XmlElement stamp = Append(unsignedSignature, "SignatureTimeStamp");
            stamp.SetAttribute("Id", "SignatureTimeStamp-" + suffix);
            Append(stamp, "CanonicalizationMethod", ns: Ds, prefix: "ds").SetAttribute("Algorithm", SignedXml.XmlDsigC14NTransformUrl);
            XmlElement timeStampToken = Append(stamp, "EncapsulatedTimeStamp", Convert.ToBase64String(token));
            timeStampToken.SetAttribute("Encoding", "http://uri.etsi.org/01903/v1.2.2#DER");
            return Encoding.UTF8.GetBytes(finalDocument.OuterXml);
        }
        return Encoding.UTF8.GetBytes(result.OuterXml);
    }

    private static byte[] Hash(byte[] data, HashAlgorithmName hash) =>
        hash == HashAlgorithmName.SHA256 ? SHA256.HashData(data) : SHA1.HashData(data);

    private static byte[] CoSign(byte[] container, X509Certificate2 certificate, string algorithm,
        string signatureType, string signFormat, RSA? signingKey, Func<byte[], byte[]>? timestampProvider)
    {
        if (!string.Equals(signatureType, "Embedded", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Co-signing requires Embedded signatures.");
        if (container.Length > 16 * 1024 * 1024) throw new ArgumentException("The XAdES container exceeds the 16 MiB limit.");
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = 16 * 1024 * 1024, MaxCharactersFromEntities = 0
        };
        using (var input = new MemoryStream(container, writable: false))
        using (var reader = XmlReader.Create(input, settings))
        {
            int nodes = 0;
            while (reader.Read())
                if (reader.Depth > 64 || ++nodes > 100_000)
                    throw new ArgumentException("The XAdES container exceeds the XML depth or node limit.");
        }
        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        using (var input = new MemoryStream(container, writable: false))
        using (var reader = XmlReader.Create(input, settings)) document.Load(reader);
        XmlElement root = document.DocumentElement ?? throw new ArgumentException("The XAdES container is empty.");
        List<XmlElement> signatures;
        if (root.LocalName == "Signature" && root.NamespaceURI == Ds) signatures = [root];
        else if (root.Name == "SignatureHolder" && root.NamespaceURI.Length == 0 && root.Attributes.Count == 0)
        {
            signatures = root.ChildNodes.OfType<XmlElement>().ToList();
            if (signatures.Any(element => element.LocalName != "Signature" || element.NamespaceURI != Ds))
                throw new ArgumentException("The XAdES holder must contain only signatures.");
        }
        else throw new ArgumentException("Unsupported XAdES container root.");
        // shortcut: at most 32 signatures per container; increase after measuring larger signing batches.
        if (signatures.Count is 0 or >= 32 || document.GetElementsByTagName("Signature", Ds).Count != signatures.Count)
            throw new ArgumentException("The XAdES container has too many signatures or contains nested signatures.");
        var ids = new Dictionary<string, XmlElement>(StringComparer.Ordinal);
        foreach (XmlElement element in document.GetElementsByTagName("*"))
        foreach (XmlAttribute attribute in element.Attributes)
            if (attribute.LocalName is "Id" or "ID" or "id")
                if (attribute.Value.Length == 0 || !ids.TryAdd(attribute.Value, element))
                    throw new ArgumentException("The XAdES container contains empty or duplicate IDs.");
        byte[]? payload = null;
        var originals = new List<(XmlElement Signature, byte[] Certificate)>();
        foreach (XmlElement signature in signatures)
        {
            var signedXml = new SignedXml(document) { Resolver = null! };
            signedXml.LoadXml(signature);
            if (signedXml.SignedInfo!.CanonicalizationMethod is not (SignedXml.XmlDsigC14NTransformUrl or
                SignedXml.XmlDsigC14NWithCommentsTransformUrl or SignedXml.XmlDsigExcC14NTransformUrl or SignedXml.XmlDsigExcC14NWithCommentsTransformUrl))
                throw new ArgumentException("Unsupported XAdES canonicalization method.");
            var references = signedXml.SignedInfo.References.Cast<Reference>().ToList();
            if (references.Count != 2 || references.Count(reference => reference.Type == "http://uri.etsi.org/01903#SignedProperties") != 1)
                throw new ArgumentException("Co-signing requires one signed-properties reference and one embedded payload reference.");
            XmlElement? fileObject = null;
            foreach (Reference reference in references)
            {
                if (reference.Uri is not { Length: > 1 } uri || uri[0] != '#' || reference.TransformChain.Count != 0 ||
                    !ids.TryGetValue(uri[1..], out XmlElement? target))
                    throw new ArgumentException("Co-signing accepts only direct same-document references without transforms.");
                XmlConvert.VerifyNCName(uri[1..]);
                if (reference.Type == "http://uri.etsi.org/01903#SignedProperties")
                {
                    if (target.LocalName != "SignedProperties" || target.NamespaceURI != XadesNamespace ||
                        !IsDescendant(target, signature)) throw new ArgumentException("Invalid signed-properties reference.");
                }
                else
                {
                    if (target.LocalName != "Object" || target.NamespaceURI != Ds || target.ParentNode != signature ||
                        target.ChildNodes.Cast<XmlNode>().Any(node => node.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)))
                        throw new ArgumentException("The payload reference must identify a direct Base64 data object.");
                    fileObject = target;
                }
            }
            if (fileObject is null) throw new ArgumentException("The XAdES container has no authenticated payload.");
            byte[] signer = VerifyEmbeddedSignature(signedXml);
            byte[] decoded = Convert.FromBase64String(fileObject.InnerText);
            if (payload is not null && !payload.AsSpan().SequenceEqual(decoded))
                throw new ArgumentException("The XAdES signatures do not authenticate the same payload.");
            payload = decoded;
            originals.Add((signature, signer));
        }
        byte[] additional = Sign(payload!, certificate, algorithm, signatureType, signFormat,
            signingKey: signingKey, timestampProvider: timestampProvider);
        if (root.LocalName == "Signature" && root.NamespaceURI == Ds)
        {
            XmlElement holder = document.CreateElement("SignatureHolder");
            document.ReplaceChild(holder, root);
            holder.AppendChild(root);
            root = holder;
        }
        var additionalDocument = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        additionalDocument.LoadXml(Encoding.UTF8.GetString(additional));
        root.AppendChild(document.ImportNode(additionalDocument.DocumentElement!, deep: true));
        foreach (var original in originals)
        {
            var signedXml = new SignedXml(document) { Resolver = null! };
            signedXml.LoadXml(original.Signature);
            using var signer = X509CertificateLoader.LoadCertificate(original.Certificate);
            if (!signedXml.CheckSignature(signer, verifySignatureOnly: true))
                throw new CryptographicException("Appending a signature changed an existing signature's canonical context.");
        }
        return Encoding.UTF8.GetBytes(root.OuterXml);
    }

    private static bool IsDescendant(XmlElement element, XmlElement ancestor)
    {
        for (XmlNode? parent = element.ParentNode; parent is not null; parent = parent.ParentNode)
            if (parent == ancestor) return true;
        return false;
    }

    private static byte[] VerifyEmbeddedSignature(SignedXml signedXml)
    {
        if (signedXml.KeyInfo is null || signedXml.KeyInfo.Cast<KeyInfoClause>().Any(clause => clause is not KeyInfoX509Data))
            throw new ArgumentException("Co-signing requires an embedded X509 signing certificate.");
        foreach (KeyInfoX509Data data in signedXml.KeyInfo)
        {
            if (data.Certificates is null) continue;
            foreach (X509Certificate candidate in data.Certificates)
            {
                using var certificate = X509CertificateLoader.LoadCertificate(candidate.GetRawCertData());
                if (signedXml.CheckSignature(certificate, verifySignatureOnly: true)) return certificate.RawData;
            }
        }
        throw new CryptographicException("An existing XAdES signature or its payload has been modified.");
    }

    private static XmlElement Append(XmlElement parent, string name, string? text = null, string? ns = null, string prefix = "xades")
    {
        XmlElement child = parent.OwnerDocument!.CreateElement(prefix, name, ns ?? XadesNamespace);
        if (text is not null) child.InnerText = text;
        parent.AppendChild(child);
        return child;
    }

    private sealed class PropertiesSignedXml(XmlElement properties) : SignedXml
    {
        public override XmlElement? GetIdElement(XmlDocument? document, string idValue) =>
            idValue == properties.GetAttribute("Id") ? properties : base.GetIdElement(document, idValue);
    }
}
