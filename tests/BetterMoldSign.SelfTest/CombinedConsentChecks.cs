using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using BetterMoldSign.Server;

internal static class CombinedConsentChecks
{
    public static void Run()
    {
        using var rsa = RSA.Create(2048);
        using var original = new CertificateRequest("CN=Combined approval", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var other = new CertificateRequest("CN=Other signer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        byte[] data = "synthetic approval sample"u8.ToArray();
        var selection = WindowsCertificates.Describe(original, "synthetic token", "synthetic certificate", true, false);
        List<string> events = [];
        var catalog = new Catalog(selection, original, events);
        var consent = new Consent(original, data, events);
        void Submit(CertificateModel selected, bool pdf = false)
        {
            var defaults = pdf ? new PdfSignatureAppearanceOptions() : null;
            byte[] result = ServerEndpoints.SignWithApproval(catalog, consent, selected, "https://synthetic.invalid", data,
                pdf ? "PDF document signing" : "raw digest signing", defaults, (_, appearance) =>
                {
                    Check((appearance is not null) == pdf, "approved PDF appearance reaches its own request");
                    events.Add("sign");
                    if (catalog.Managed)
                    {
                        var bytes = catalog.Pin!("trusted token");
                        Check(bytes.SequenceEqual(new byte[] { 31, 32 }), "the provider receives the local secret once");
                        Rejects<OperationCanceledException>(() => catalog.Pin("trusted token"));
                    }
                    return [42];
                });
            Check(result is [42], "signed result returned");
        }
        foreach (bool pdf in new[] { false, true })
        {
            events.Clear();
            Submit(selection with { Label = "untrusted label" }, pdf);
            Check(events.SequenceEqual(["inspect", "approve+pin", "open", "sign"]), "one prompt, then provider open and signing");
            Check(consent.LastPin is [0, 0], "consumed bytes cleared at completion");
            Rejects<OperationCanceledException>(() => catalog.Pin!("trusted token"));
        }
        consent.Deny = true;
        events.Clear();
        Rejects<OperationCanceledException>(() => Submit(selection));
        Check(events.SequenceEqual(["inspect", "approve+pin"]), "rejection prevents provider access");
        consent.Deny = false;
        catalog.FailOpen = true;
        Rejects<CryptographicException>(() => Submit(selection));
        Check(consent.LastPin is [0, 0], "unused secret cleared on provider failure");
        catalog.FailOpen = false;

        catalog.Returned = other;
        events.Clear();
        Rejects<CryptographicException>(() => Submit(selection));
        Check(!events.Contains("sign") && consent.LastPin is [0, 0], "provider substitution never signs and clears PIN");
        catalog.Returned = original;
        events.Clear();
        Rejects<CryptographicException>(() => Submit(selection with { ProviderId = "unconfigured" }));
        Rejects<CryptographicException>(() => Submit(selection with { CertificateBase64 = Convert.ToBase64String(other.RawData) }));
        Check(events.SequenceEqual(["inspect", "inspect"]), "unmatched public selections never solicit a PIN");
        catalog.Managed = false;
        events.Clear();
        Submit(selection);
        Check(events.SequenceEqual(["inspect", "approve", "open", "sign"]) && consent.LastPin is null,
            "provider-owned authentication collects no local PIN");
        Rejects<OperationCanceledException>(() => catalog.Pin!("unexpected"));
        using var configured = new Pkcs11Certificates([], _ => throw new InvalidOperationException("unexpected PIN request"));
        Rejects<CryptographicException>(() => configured.RequiresSigningPin(selection with { ProviderId = "PKCS11:unknown:token" }));
        Console.WriteLine("Combined signing approval and one-operation PIN lifetime checks passed.");
    }

    private sealed class Consent(X509Certificate2 expected, byte[] bytes, List<string> events) : ISigningConsent
    {
        public bool Deny { get; set; }
        public byte[]? LastPin { get; private set; }
        public bool Confirm(string owner, X509Certificate2 cert, byte[] data, string operation) => throw new InvalidOperationException("Old prompt used");
        public string RequestPin(string label) => throw new InvalidOperationException("Separate PIN prompt used");
        public SigningApproval ApproveSigning(string owner, X509Certificate2 cert, byte[] data, string operation, bool requiresPin,
            PdfSignatureAppearanceOptions? defaults)
        {
            Check(owner == "https://synthetic.invalid" && bytes.SequenceEqual(data) && cert.RawData.SequenceEqual(expected.RawData)
                && operation == (defaults is null ? "raw digest signing" : "PDF document signing"), "approval uses exact operation details");
            events.Add(requiresPin ? "approve+pin" : "approve");
            if (Deny) throw new OperationCanceledException();
            LastPin = requiresPin ? [31, 32] : null;
            return new SigningApproval(LastPin, defaults?.Copy());
        }
    }

    private sealed class Catalog(CertificateModel expected, X509Certificate2 certificate, List<string> events) : ICertificateCatalog
    {
        public bool Managed { get; set; } = true;
        public bool FailOpen { get; set; }
        public X509Certificate2 Returned { get; set; } = certificate;
        public Func<string, byte[]>? Pin { get; private set; }
        public List<CertificateModel> Enumerate(bool privateOnly, bool validated, CancellationToken token) => throw new NotSupportedException();
        public SigningIdentity Open(CertificateModel selected) => throw new InvalidOperationException("Unscoped open");
        public bool RequiresSigningPin(CertificateModel selected)
        {
            events.Add("inspect");
            if (expected.ProviderId != selected.ProviderId || expected.CertificateBase64 != selected.CertificateBase64)
                throw new CryptographicException("Synthetic provider mismatch");
            return Managed;
        }
        public SigningIdentity Open(CertificateModel selected, Func<string, byte[]> operationPin)
        {
            events.Add("open");
            if (FailOpen) throw new CryptographicException("Synthetic open failure");
            Pin = operationPin;
            return new SigningIdentity(X509CertificateLoader.LoadCertificate(Returned.RawData));
        }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void Rejects<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
