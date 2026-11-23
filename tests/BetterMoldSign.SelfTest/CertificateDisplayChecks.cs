using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;

internal static class CertificateDisplayChecks
{
    public static void Run()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Same Name,O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        string windows = WindowsCertificates.GetDisplayName(certificate, "MSCSP");
        string token = WindowsCertificates.GetDisplayName(certificate, "PKCS11:module:token", "  Test token  ");
        string epass = WindowsCertificates.GetDisplayName(certificate, "PCSC:EPASS2003:token", "ePass2003");
        if (!windows.Contains("| Windows |", StringComparison.Ordinal) || !token.Contains("USB token/card (Test token)", StringComparison.Ordinal)
            || !epass.Contains("USB token/card (ePass2003)", StringComparison.Ordinal)
            || !windows.Contains("Issuer: Same Name", StringComparison.Ordinal) || !token.Contains("Expires: ", StringComparison.Ordinal) || windows == token)
            throw new InvalidOperationException("Same-name Windows/token certificates must have distinct, informative display labels.");
        if (WindowsCertificates.IsDirectTokenProvider(null) || WindowsCertificates.IsDirectTokenProvider("MSCSP")
            || WindowsCertificates.IsDirectTokenProvider("PCSC:unrecognized"))
            throw new InvalidOperationException("Only recognized direct providers should imply connected token hardware.");
        if (WindowsCertificates.Describe(certificate, "MSCSP", "unchanged-id", true, false).CertificateId != "unchanged-id")
            throw new InvalidOperationException("Display labels must not alter cryptographic lookup identity.");
        Console.WriteLine("Certificate display checks passed.");
    }
}
