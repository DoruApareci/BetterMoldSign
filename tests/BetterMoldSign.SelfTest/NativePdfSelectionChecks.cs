using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using BetterMoldSign.Server;

internal static class NativePdfSelectionChecks
{
    public static void Run()
    {
        using var key = RSA.Create(2048);
        using var first = new CertificateRequest("CN=First native signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var second = new CertificateRequest("CN=Second native signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var a = WindowsCertificates.Describe(first, "MSCSP", "first", true, false);
        var b = WindowsCertificates.Describe(second, "PCSC:EPASS2003:synthetic", "second", false, false);
        var catalog = new Catalog(a, b, second);
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ecCertificate = new CertificateRequest("CN=Unsupported EC token", ec, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        catalog.Extra = WindowsCertificates.Describe(ecCertificate, "PCSC:EPASS2003:unsupported", "ec", true, false);
        var consent = new Consent();
        byte[] data = "synthetic native document"u8.ToArray();
        byte[] Submit() => ServerEndpoints.SignWithPdfSelection(catalog, consent, "native:test", data, new PdfSignatureAppearanceOptions(), (identity, appearance) =>
        {
            Check(identity.Certificate.RawData.SequenceEqual(second.RawData) && appearance is not null, "chosen identity/appearance did not reach signing");
            Check(catalog.Pin!("synthetic").SequenceEqual(new byte[] { 11, 12 }), "PIN not scoped to chosen identity");
            Reject<OperationCanceledException>(() => catalog.Pin!("synthetic"));
            return [42];
        });
        Check(Submit() is [42] && catalog.OpenCount == 1 && consent.LastPin is [0, 0], "selection did not sign once or clear PIN");
        consent.Deny = true;
        Reject<OperationCanceledException>(() => Submit());
        Check(catalog.OpenCount == 1, "cancellation opened a provider");
        consent.Deny = false; consent.Substitute = true;
        Reject<CryptographicException>(() => Submit());
        Check(catalog.OpenCount == 1 && consent.LastPin is [0, 0], "unoffered identity opened a provider or retained PIN");
        consent.Substitute = false; catalog.ReturnWrongIdentity = true;
        Reject<CryptographicException>(() => Submit());
        Check(consent.LastPin is [0, 0], "mismatched provider identity retained PIN");
        catalog.ReturnWrongIdentity = false;
        consent.BeforeApprove = () => catalog.PinRequired = false;
        Reject<CryptographicException>(() => Submit());
        Check(consent.LastPin is [0, 0], "changed authentication requirements retained PIN");
        consent.BeforeApprove = null; catalog.PinRequired = true; catalog.Disabled = true;
        Reject<NotSupportedException>(() => Submit());
        Console.WriteLine("Native PDF review checks passed: offered identity, cancel, substitution, PIN scope and provider binding.");
    }

    private sealed class Consent : ISigningConsent
    {
        public bool Deny { get; set; }
        public bool Substitute { get; set; }
        public Action? BeforeApprove { get; set; }
        public byte[]? LastPin { get; private set; }
        public SigningApproval ApprovePdfSelection(string requester, IReadOnlyList<PdfSigningCertificateChoice> choices, byte[] data, PdfSignatureAppearanceOptions defaults)
        {
            Check(requester == "native:test" && choices.Count == 2 && choices[0].RequiresPin, "native review lacks offered identities");
            if (Deny) throw new OperationCanceledException();
            BeforeApprove?.Invoke();
            LastPin = [11, 12];
            return new SigningApproval(LastPin, defaults.Copy()) { Certificate = Substitute ? choices[0].Certificate with { ProviderId = "foreign" } : choices[0].Certificate };
        }
    }

    private sealed class Catalog(CertificateModel a, CertificateModel b, X509Certificate2 second) : ICertificateCatalog
    {
        public bool Disabled { get; set; }
        public CertificateModel? Extra { get; set; }
        public bool PinRequired { get; set; } = true;
        public bool ReturnWrongIdentity { get; set; }
        public int OpenCount { get; private set; }
        public Func<string, byte[]>? Pin { get; private set; }
        public List<CertificateModel> Enumerate(bool privateOnly, bool validated, CancellationToken cancellationToken = default) => Disabled ? [] : Extra is null ? [a, b] : [a, b, Extra];
        public bool RequiresSigningPin(CertificateModel certificate) => certificate == b && PinRequired;
        public SigningIdentity Open(CertificateModel certificate) => throw new InvalidOperationException("Unscoped provider access");
        public SigningIdentity Open(CertificateModel certificate, Func<string, byte[]> operationPin)
        {
            Check(certificate == b, "selected certificate changed before provider open");
            OpenCount++; Pin = operationPin;
            return new SigningIdentity(X509CertificateLoader.LoadCertificate(ReturnWrongIdentity ? Convert.FromBase64String(a.CertificateBase64!) : second.RawData));
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("Native PDF review: " + message); }
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
