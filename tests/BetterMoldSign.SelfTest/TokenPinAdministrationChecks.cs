using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using BetterMoldSign.Server;

internal static class TokenPinAdministrationChecks
{
    public static void Run()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Synthetic PIN bridge", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var selection = WindowsCertificates.Describe(certificate, Epass2003Certificates.ProviderPrefix + new string('A', 64), certificate.GetCertHashString(HashAlgorithmName.SHA256), false, false);
        byte[] der = TokenPinAdministration.ValidateSelection(selection);
        Check(der.AsSpan().SequenceEqual(certificate.RawData), "Selected DER changed.");
        TokenPinAdministration.MatchLiveCertificate(selection, der, [selection with { Label = "different display label" }]);
        Reject(() => TokenPinAdministration.ValidateSelection(selection with { ProviderId = "MSCSP" }));
        Reject(() => TokenPinAdministration.ValidateSelection(selection with { CertificateBase64 = "invalid" }));
        Reject(() => TokenPinAdministration.ValidateSelection(selection with { CertificateBase64 = Convert.ToBase64String([1, 2, 3]) }));
        Reject(() => TokenPinAdministration.MatchLiveCertificate(selection, der, []));
        Reject(() => TokenPinAdministration.MatchLiveCertificate(selection, der, [selection, selection]));
        Reject(() => TokenPinAdministration.MatchLiveCertificate(selection, der, [selection with { ProviderId = selection.ProviderId + "other" }]));
        Reject(() => TokenPinAdministration.MatchLiveCertificate(selection, der, [selection with { CertificateId = "other" }]));
        Reject(() => TokenPinAdministration.MatchLiveCertificate(selection, der, [selection with { CertificateBase64 = Convert.ToBase64String([1, 2, 3]) }]));

        const string moduleHash = "989BA3E6ADF82CC839FB8E390BDDE4A7B8E9F2F1105B76497A75F63CCE466707";
        var middleware = selection with { ProviderId = "PKCS11:" + moduleHash + ":" + new string('B', 64), CertificateId = "a1b2" };
        Check(TokenPinAdministration.MatchMiddlewareCertificate(der, [middleware]) == middleware, "Middleware certificate was not bound.");
        Reject(() => TokenPinAdministration.MatchMiddlewareCertificate(der, []));
        Reject(() => TokenPinAdministration.MatchMiddlewareCertificate(der, [middleware, middleware]));
        Reject(() => TokenPinAdministration.MatchMiddlewareCertificate(der, [middleware with { CertificateBase64 = Convert.ToBase64String([1, 2, 3]) }]));
        Reject(() => TokenPinAdministration.MatchMiddlewareCertificate(der, [middleware with { ProviderId = "PKCS11:wrong:synthetic" }]));
        Reject(() => TokenPinAdministration.MatchMiddlewareCertificate(der, [middleware with { ProviderId = "MSCSP" }]));
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "synthetic-pin-module-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string module = Path.Combine(directory, "invalid.dll");
        File.WriteAllBytes(module, [1, 2, 3, 4]);
        Reject(() => TokenPinAdministration.OpenVerifiedModule(module).Dispose());
        using (File.Open(module, FileMode.Open, FileAccess.Write, FileShare.None)) { }
        Console.WriteLine("PIN bridge identity and module-integrity checks passed; synthetic metadata only, no native module or PIN operation.");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is ArgumentException or FormatException or CryptographicException or NotSupportedException or InvalidDataException) { return; }
        throw new InvalidOperationException("Unsafe PIN bridge identity was accepted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
