using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using BetterMoldSign.Desktop;

internal static class PortalSetupChecks
{
    public static void Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "portal-setup-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new ServerOptions { Pkcs11Modules = [Path.Combine(directory, "synthetic-provider.dll")] };
            PortalSetup.Prepare(options, Path.Combine(directory, "settings.json"));
            options.Validate();
            Check(options.HttpPort == 18480 && options.HttpsPort == 18443, "Compatibility ports were not selected.");
            Check(!string.IsNullOrEmpty(options.TlsCertificatePassword), "Generated TLS PFX has no password.");
            using var certificate = PortalSetup.LoadManagedCertificate(options);
            Check(certificate.HasPrivateKey && certificate.MatchesHostname("localhost.cts.md", false, false)
                && !certificate.MatchesHostname("unrelated.invalid", false, false), "TLS identity or hostname binding is wrong.");
            Check(certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority == false,
                "The app must generate a server certificate, not a general CA.");
            PortalCertificateInfo info = PortalSetup.Inspect(options);
            Check(!info.Trusted && File.Exists(info.PublicCertificatePath), "Preparation installed trust or did not export its public review certificate.");
            Check(info.Sha256 == certificate.GetCertHashString(HashAlgorithmName.SHA256), "The review fingerprint does not bind the TLS certificate.");
            string original = options.TlsCertificatePath!;
            PortalSetup.Prepare(options, Path.Combine(directory, "settings.json"));
            Check(options.TlsCertificatePath == original, "Repeated preparation replaced an existing TLS identity.");
            try { PortalSetup.Trust(options, new string('0', 64)); throw new InvalidOperationException("A changed/unapproved certificate reached trust installation."); }
            catch (InvalidOperationException error) when (error.Message.Contains("changed after review", StringComparison.Ordinal)) { }
            options.ManagedTlsCertificateSha256 = new string('0', 64);
            try { using var invalid = PortalSetup.LoadManagedCertificate(options); throw new InvalidOperationException("A mismatched managed TLS identity was accepted."); }
            catch (InvalidOperationException error) when (error.Message.Contains("expired, changed, or invalid", StringComparison.Ordinal)) { }
            Console.WriteLine("Portal setup checks passed: local TLS generation, exact host/fingerprint binding, idempotence, no trust write without approval.");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Portal setup check failed: " + message);
    }
}
