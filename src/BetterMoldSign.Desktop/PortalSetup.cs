using System.IO;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using BetterMoldSign.Core;

namespace BetterMoldSign.Desktop;

public sealed record PortalCertificateInfo(string Sha256, string PublicCertificatePath, DateTime ExpiresUtc, bool Trusted);

public static class PortalSetup
{
    public const string HostName = "localhost.cts.md";

    public static void Prepare(ServerOptions options, string settingsPath)
    {
        if (!Path.IsPathFullyQualified(settingsPath)) throw new ArgumentException("The settings path must be absolute.");
        options.HttpPort = 18480;
        options.HttpsPort = 18443;
        if (string.IsNullOrWhiteSpace(options.TlsCertificatePath))
        {
            string directory = Path.Combine(Path.GetDirectoryName(settingsPath)!, "tls");
            Directory.CreateDirectory(directory);
            RestrictDirectory(directory);
            using RSA rsa = RSA.Create(3072);
            var request = new CertificateRequest("CN=BetterMoldSign localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(HostName);
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            names.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(365));
            string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            string pfxPath = Path.Combine(directory, fingerprint + ".pfx");
            string password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            byte[] pfx = certificate.Export(X509ContentType.Pfx, password);
            try
            {
                using var pfxFile = new FileStream(pfxPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                pfxFile.Write(pfx);
            }
            finally { CryptographicOperations.ZeroMemory(pfx); }
            File.WriteAllBytes(Path.ChangeExtension(pfxPath, ".cer"), certificate.RawData);
            options.TlsCertificatePath = pfxPath;
            options.TlsCertificatePassword = password;
            options.ManagedTlsCertificateSha256 = fingerprint;
        }
        // Devices use Windows CSP/CNG by default; vendor DLL loading is explicit legacy configuration only.
    }

    public static PortalCertificateInfo Inspect(ServerOptions options)
    {
        using X509Certificate2 certificate = LoadManagedCertificate(options);
        bool trusted = false;
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        foreach (X509Certificate2 candidate in store.Certificates)
            using (candidate)
                trusted |= CryptographicOperations.FixedTimeEquals(candidate.RawData, certificate.RawData);
        return new PortalCertificateInfo(certificate.GetCertHashString(HashAlgorithmName.SHA256),
            Path.ChangeExtension(options.TlsCertificatePath!, ".cer"), certificate.NotAfter.ToUniversalTime(), trusted);
    }

    public static void Trust(ServerOptions options, string approvedSha256)
    {
        using X509Certificate2 certificate = LoadManagedCertificate(options);
        string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (!string.Equals(fingerprint, approvedSha256, StringComparison.Ordinal))
            throw new InvalidOperationException("The certificate changed after review. Review its fingerprint again.");
        using X509Certificate2 publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(publicCertificate);
    }

    public static X509Certificate2 LoadManagedCertificate(ServerOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ManagedTlsCertificateSha256) || string.IsNullOrWhiteSpace(options.TlsCertificatePath))
            throw new InvalidOperationException("Prepare the app's localhost certificate first. Custom TLS certificates keep their existing trust setup.");
        X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(options.TlsCertificatePath,
            options.TlsCertificatePassword, X509KeyStorageFlags.EphemeralKeySet);
        try
        {
            if (!string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), options.ManagedTlsCertificateSha256, StringComparison.Ordinal)
                || !certificate.HasPrivateKey || !certificate.MatchesHostname(HostName, allowWildcards: false, allowCommonName: false)
                || !certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)
                || certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow
                || !certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(extension => !extension.CertificateAuthority)
                || !certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(extension => extension.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1")))
                throw new InvalidOperationException("The managed localhost certificate is expired, changed, or invalid.");
            return certificate;
        }
        catch { certificate.Dispose(); throw; }
    }

    private static void RestrictDirectory(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("A signed-in Windows user is required.");
        foreach (var identity in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }
}
