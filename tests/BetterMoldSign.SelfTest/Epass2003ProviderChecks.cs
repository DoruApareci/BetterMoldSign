using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class Epass2003ProviderChecks
{
    public static void Run()
    {
        using var rsa = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Synthetic provider", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        uint generation = 1;
        bool present = true;
        int probes = 0, pins = 0;
        using var provider = new Epass2003Certificates(_ => { pins++; return []; },
            () => new([new("Synthetic reader", present, Epass2003Discovery.ObservedAtr, generation)], []),
            _ => { probes++; return new(true, 1, false, [new(certificate.GetCertHashString(HashAlgorithmName.SHA256), Convert.ToBase64String(certificate.RawData), "0102")], true) { CardSerialHex = "1020304050607080" }; });
        Check(provider.EnumerateCached(false).Count == 0 && probes == 0, "Passive polling opened a token.");
        var selection = provider.Enumerate(false).Single();
        Check(probes == 1 && pins == 0 && selection.ProviderId!.StartsWith(Epass2003Certificates.ProviderPrefix, StringComparison.Ordinal), "Discovery used PIN or lost native identity.");
        Check(provider.Enumerate(false).Count == 1 && provider.EnumerateCached(false).Count == 1 && probes == 1, "Repeated discovery reopened an unchanged token.");
        using (var identity = provider.Open(selection))
        {
            Check(pins == 0, "Preparing a signing identity requested a PIN before hashing.");
            try { _ = identity.RsaKey!.SignHash(SHA256.HashData("synthetic"u8), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); throw new InvalidOperationException("Canceled PIN accepted."); }
            catch (OperationCanceledException) { }
            Check(pins == 1, "PIN request repeated or was bypassed.");
        }
        generation++;
        Check(provider.EnumerateCached(false).Count == 0 && probes == 1, "Card reinsertion retained stale identity or opened transport from polling.");
        Check(provider.Enumerate(false).Count == 1 && probes == 2, "Explicit refresh missed a reinserted card.");
        present = false;
        Check(provider.EnumerateCached(false).Count == 0 && probes == 2, "Removed token remained selectable.");
        int previousPins = pins;
        using (var identity = provider.Open(selection))
        {
            try { _ = identity.RsaKey!.SignHash(SHA256.HashData("synthetic"u8), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); throw new InvalidOperationException("Removed token accepted."); }
            catch (CryptographicException) { }
        }
        Check(pins == previousPins, "Removed token reached PIN entry.");
        try { using var identity = provider.Open(selection with { ProviderId = Epass2003Certificates.ProviderPrefix + "untrusted label" }); throw new InvalidOperationException("Malformed provider accepted."); }
        catch (ArgumentException) { }
        using (var identity = provider.Open(selection, () => throw new CryptographicException("Synthetic permission revoked")))
        {
            try { _ = identity.RsaKey!.SignHash(SHA256.HashData("synthetic"u8), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); throw new InvalidOperationException("Revoked permission accepted."); }
            catch (CryptographicException error) when (error.Message == "Synthetic permission revoked") { }
        }
        Check(pins == previousPins, "Revoked certificate permission reached PIN entry.");
        Console.WriteLine("Independent provider checks passed: passive polling, cached discovery, insertion identity, canceled PIN and lazy key use; no hardware accessed.");
    }
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
