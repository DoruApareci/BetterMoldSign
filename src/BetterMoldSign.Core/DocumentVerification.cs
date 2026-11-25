using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PdfSharp.Pdf.Signatures;

namespace BetterMoldSign.Core;

public sealed record DocumentVerificationReport(bool IsValid, IReadOnlyList<DocumentSignatureSummary> Signatures, IReadOnlyList<string> Errors)
{
    public string TrustEvaluation => "NotEvaluated";
    public bool Parsed { get; init; } = true;
    public bool ModifiedAfterSigning => Signatures.Count > 0 &&
        (Signatures.Any(signature => signature.HasDisallowedChanges) || !Signatures.Any(signature => signature.CoversCurrentDocument));
}

public sealed record DocumentSignatureSummary(string FieldName, string SignerName, string CertificateSha256,
    DateTimeOffset? SigningTime, int Revision, int RevisionCount, bool CoversCurrentDocument, bool IntegrityValid,
    string Format, IReadOnlyList<string> Errors)
{
    public IReadOnlyList<string> Findings { get; init; } = [];
    public string Organization { get; init; } = "";
    public bool HasDisallowedChanges { get; init; }
}

public static class DocumentVerification
{
    public static DocumentVerificationReport VerifyPdf(byte[] data) => VerifyPdfAsync(data).GetAwaiter().GetResult();

    public static async Task<DocumentVerificationReport> VerifyPdfAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is 0 or > ServerOptions.MaximumDocumentBytes)
            return new(false, [], ["Choose a non-empty PDF no larger than 10 MiB."]) { Parsed = false };
        IReadOnlyList<PdfSignatureVerification> verified;
        try
        {
            verified = await PdfSignatureVerifier.VerifyAsync(data, new PdfSignatureVerificationOptions
            {
                TrustedRoots = [], Revocation = PdfRevocationCheck.None, MaxRevisions = 32, MaxSignatures = 32
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
        {
            return new(false, [], [$"The PDF could not be verified ({error.GetType().Name}). It may be malformed, encrypted, or exceed the supported revision/signature limits."]) { Parsed = false };
        }
        try
        {
            var signatures = new List<DocumentSignatureSummary>(verified.Count);
            var errors = new List<string>();
            foreach (PdfSignatureVerification result in verified)
            {
                string[] failures = result.Reasons.Where(reason => !IsExcludedTrustFinding(reason)).Distinct().ToArray();
                bool intact = result.Intact && result.Status != PdfSignatureStatus.Invalid
                    && result.ForbiddenChange is null && result.UnexpectedChange is null && failures.Length == 0;
                if (!intact && failures.Length == 0) failures = ["The signature or its later document changes could not be verified."];
                var signer = result.Signer;
                signatures.Add(new DocumentSignatureSummary(result.FieldName, signer?.GetNameInfo(X509NameType.SimpleName, false) ?? "Unknown signer",
                    signer?.GetCertHashString(HashAlgorithmName.SHA256) ?? "", result.ClaimedSigningTime,
                    result.Revision, result.Revisions, result.CoversWholeFile, intact, result.SubFilter, failures)
                    {
                        Findings = result.Reasons.ToArray(),
                        Organization = signer is null ? "" : ReadOrganization(signer.SubjectName.RawData),
                        HasDisallowedChanges = result.ForbiddenChange is not null || result.UnexpectedChange is not null
                    });
                errors.AddRange(failures.Select(reason => $"{result.FieldName}: {reason}"));
            }
            if (signatures.Count == 0) errors.Add("This PDF contains no signatures.");
            else if (!signatures.Any(signature => signature.CoversCurrentDocument))
                errors.Add("No signature covers the current document. Later unsigned changes require review.");
            return new(errors.Count == 0 && signatures.All(signature => signature.IntegrityValid), signatures, errors);
        }
        finally
        {
            foreach (PdfSignatureVerification result in verified)
            {
                result.Signer?.Dispose();
                result.TimeStampAuthority?.Dispose();
                foreach (X509Certificate2 certificate in result.Chain) certificate.Dispose();
            }
        }
    }

    private static string ReadOrganization(ReadOnlyMemory<byte> subjectDer)
    {
        try
        {
            var reader = new AsnReader(subjectDer, AsnEncodingRules.DER);
            var name = reader.ReadSequence(); reader.ThrowIfNotEmpty();
            var values = new List<string>();
            while (name.HasData)
            {
                var rdn = name.ReadSetOf();
                while (rdn.HasData)
                {
                    var attribute = rdn.ReadSequence();
                    string oid = attribute.ReadObjectIdentifier();
                    var tag = attribute.PeekTag();
                    if (oid == "2.5.4.10" && tag.TagClass == TagClass.Universal && !tag.IsConstructed &&
                        (UniversalTagNumber)tag.TagValue is UniversalTagNumber.UTF8String or UniversalTagNumber.PrintableString or
                            UniversalTagNumber.IA5String or UniversalTagNumber.BMPString or UniversalTagNumber.T61String or
                            UniversalTagNumber.NumericString or UniversalTagNumber.VisibleString)
                    {
                        string value = attribute.ReadCharacterString((UniversalTagNumber)tag.TagValue);
                        if (!string.IsNullOrWhiteSpace(value)) values.Add(value);
                    }
                    else attribute.ReadEncodedValue();
                    attribute.ThrowIfNotEmpty();
                }
            }
            return string.Join(" · ", values);
        }
        catch (AsnContentException) { return ""; }
    }

    private static bool IsExcludedTrustFinding(string reason) =>
        // shortcut: pinned FreePDF exposes findings as text; unknown/new findings fail closed when upgrading it.
        reason.StartsWith("The certificate chain is not trusted:", StringComparison.Ordinal)
        || reason.StartsWith("The certificate is not valid at ", StringComparison.Ordinal)
        || reason.StartsWith("The signature time-stamp is not used: its authority is not a trusted time-stamp authority", StringComparison.Ordinal);
}
