using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace BetterMoldSign.Server;

public static class Program
{
    [STAThread]
    public static async Task<int> Main(string[] args)
    {
        if (args is [TokenPinAdministration.WorkerArgument])
        {
            int result = TokenPinAdministration.RunWorker();
            Environment.Exit(result);
            return result;
        }
        if (args is ["--test-epass-sign"])
        {
            try
            {
                using var consent = new ConsentBroker(new BetterMoldSign.Core.ServerOptions());
                using var provider = new BetterMoldSign.Core.Epass2003Certificates(_ => throw new OperationCanceledException("Local approval required."));
                var choices = provider.Enumerate(validated: false);
                if (choices.Count != 1) throw new InvalidOperationException("Exactly one eligible independent token certificate is required for this test.");
                var choice = choices[0];
                using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(Convert.FromBase64String(choice.CertificateBase64!));
                byte[] data = System.Text.Encoding.UTF8.GetBytes("Disposable BetterMoldSign independent STISC token signing test. Technical verification only; no agreement or portal authentication.\n");
                using var approval = consent.ApproveSigning("Local independent-token test", certificate, data,
                    "SHA-256 technical signing test", requiresPin: true, defaults: null);
                using var identity = provider.Open(choice, operationPin: approval.TakePin);
                byte[] hash = System.Security.Cryptography.SHA256.HashData(data);
                byte[] signature = BetterMoldSign.Core.SignatureAlgorithms.SignHash(identity, hash, "SHA-256");
                string directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "independent-token-signature");
                Directory.CreateDirectory(directory);
                await File.WriteAllBytesAsync(Path.Combine(directory, "statement.txt"), data);
                await File.WriteAllBytesAsync(Path.Combine(directory, "signature.bin"), signature);
                await File.WriteAllBytesAsync(Path.Combine(directory, "certificate.cer"), certificate.RawData);
                await Console.Out.WriteLineAsync("Independent RSA/SHA-256 signature verified against the selected token certificate. Public test artifacts: " + directory);
                return 0;
            }
            catch (OperationCanceledException) { return 2; }
            catch (Exception error)
            {
                await Console.Error.WriteLineAsync("Independent signing test stopped: " + error.Message);
                return 1;
            }
        }
        if (args is ["--list-readers"])
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(BetterMoldSign.Core.SmartCardDiscovery.Discover(), LegacyWire.Json));
            return 0;
        }
        if (args is ["--probe-epass"] or ["--probe-epass-protected"] or ["--probe-epass-binding"])
        {
            try
            {
                var readers = BetterMoldSign.Core.SmartCardDiscovery.Discover();
                var candidates = readers.Readers.Where(reader => reader.Present && reader.AtrHex == BetterMoldSign.Core.Epass2003Discovery.ObservedAtr).ToArray();
                if (candidates.Length != 1) throw new InvalidOperationException("Exactly one observed-profile token must be connected.");
                var result = args[0] switch
                {
                    "--probe-epass-binding" => BetterMoldSign.Core.Epass2003Discovery.ReadBinding(candidates[0]),
                    "--probe-epass-protected" => BetterMoldSign.Core.Epass2003Discovery.ReadProtected(candidates[0]),
                    _ => BetterMoldSign.Core.Epass2003Discovery.Read(candidates[0])
                };
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { result.SecureMessagingRequired, result.MessagingCipherIdentifier, result.FipsMode, result.TransportAuthenticated, CertificateSha256 = result.Certificates.Select(certificate => certificate.Sha256).ToArray(), BoundCertificateSha256 = result.BoundKeys.Select(key => key.CertificateSha256).ToArray(), result.Errors, SigningAvailable = false }, LegacyWire.Json));
                return 0;
            }
            catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                await Console.Error.WriteLineAsync(error.Message);
                return 1;
            }
        }
        bool listCertificates = args.Contains("--list-certificates", StringComparer.OrdinalIgnoreCase);
        bool listAllCertificates = args.Contains("--list-all-certificates", StringComparer.OrdinalIgnoreCase);
        bool quiet = args.Contains("--quiet", StringComparer.OrdinalIgnoreCase);
        string[] serverArgs = args.Where(a => !a.Equals("--headless", StringComparison.OrdinalIgnoreCase)
            && !a.Equals("--list-certificates", StringComparison.OrdinalIgnoreCase)
            && !a.Equals("--list-all-certificates", StringComparison.OrdinalIgnoreCase)
            && !a.Equals("--quiet", StringComparison.OrdinalIgnoreCase)).ToArray();
        try
        {
            var commandLine = new ConfigurationBuilder().AddCommandLine(serverArgs).Build();
            string? explicitSettings = commandLine["settings"];
            if (explicitSettings is not null && !Path.IsPathFullyQualified(explicitSettings))
                throw new ArgumentException("The settings file path must be absolute.");
            if (explicitSettings is null && commandLine["database"] is null && File.Exists(BetterMoldSign.Core.ProfileDatabase.DefaultPath))
                serverArgs = [.. serverArgs, "--database", BetterMoldSign.Core.ProfileDatabase.DefaultPath];
            else if (explicitSettings is null && commandLine["database"] is null)
            {
                string settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterMoldSign", "settings.json");
                if (File.Exists(settings)) serverArgs = [.. serverArgs, "--settings", settings];
            }
            await using WebApplication app = quiet || listCertificates || listAllCertificates
                ? ServerApplication.Build(serverArgs, builder => builder.Logging.ClearProviders())
                : ServerApplication.Build(serverArgs);
            if (listCertificates || listAllCertificates)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(ServerApplication.DiscoverCertificates(app.Services, includeDisabled: listAllCertificates), LegacyWire.Json));
                return 0;
            }

            await app.RunAsync();
            return 0;
        }
        catch (Exception error)
        {
            // Provider/configuration exception messages can contain paths, identities or secrets.
            await Console.Error.WriteLineAsync($"The signing server failed ({error.GetType().Name}). Check the configured ports, TLS certificate and provider modules.");
            return 1;
        }
    }
}
