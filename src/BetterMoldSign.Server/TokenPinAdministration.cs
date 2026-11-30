using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

internal static class TokenPinAdministration
{
    internal const string WorkerArgument = "--change-token-pin-worker";
    internal const string ModuleSha256 = "989BA3E6ADF82CC839FB8E390BDDE4A7B8E9F2F1105B76497A75F63CCE466707";
    private const string MiddlewareProviderPrefix = "PKCS11:" + ModuleSha256 + ":";
    private const int MaximumWorkerInputBytes = 64 * 1024;
    private const int Confirmed = 0;
    private const int Cancelled = 2;
    private const int Unconfirmed = 3;

    internal static void ChangePin(CertificateModel selection, ICertificateCatalog catalog, string theme, string language, CancellationToken token)
    {
        if (language is not ("en" or "ro" or "ru")) throw new ArgumentException("Unsupported application language.", nameof(language));
        byte[] der = ValidateSelection(selection);
        var live = MatchLiveCertificate(selection, der, catalog.EnumerateAll(token));
        string workerDirectory = RuntimeInformation.ProcessArchitecture == Architecture.X86
            ? AppContext.BaseDirectory : Path.Combine(AppContext.BaseDirectory, "pin-admin-x86");
        string worker = Path.Combine(workerDirectory, "BetterMoldSign.Server.exe");
        string module = ModulePath(workerDirectory);
        if (!File.Exists(worker) || !File.Exists(module))
            throw new NotSupportedException("The bundled x86 ePass PIN change helper is unavailable.");

        var request = new WorkerRequest(new CertificateModel
        {
            CertificateId = live.CertificateId,
            ProviderId = live.ProviderId,
            CertificateBase64 = Convert.ToBase64String(der)
        }, module, theme, language);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, LegacyWire.Json);
        if (payload.Length > MaximumWorkerInputBytes) throw new ArgumentException("The certificate is too large for PIN administration.");

        var start = new ProcessStartInfo(worker)
        {
            WorkingDirectory = workerDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(WorkerArgument);
        start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
        int result;
        try
        {
            using var moduleFile = OpenVerifiedModule(module);
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new TokenPinChangeException("The ePass PIN change helper did not start.");
            try
            {
                // Discard any native middleware output. The worker's exit status is the only result.
                Task output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                Task errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                using (var input = process.StandardInput) input.BaseStream.Write(payload);
                Task.WhenAll(output, errors).GetAwaiter().GetResult();
            }
            finally { process.WaitForExit(); }
            result = process.ExitCode;
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new TokenPinChangeException("The ePass PIN change helper did not confirm a change. No retry was made.");
        }

        if (result == Cancelled) throw new OperationCanceledException("PIN change cancelled.");
        if (result != Confirmed) throw new TokenPinChangeException("The token did not confirm a PIN change. No retry was made.");
    }


    internal static int RunWorker()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X86 || !Environment.UserInteractive) return Unconfirmed;
        try
        {
            byte[] payload = new byte[MaximumWorkerInputBytes + 1];
            using var input = Console.OpenStandardInput();
            int length = input.ReadAtLeast(payload, payload.Length, throwOnEndOfStream: false);
            if (length > MaximumWorkerInputBytes) return Unconfirmed;
            var request = JsonSerializer.Deserialize<WorkerRequest>(payload.AsSpan(0, length), LegacyWire.Json);
            string module = ModulePath(AppContext.BaseDirectory);
            if (request?.Certificate is null || !string.Equals(request.ModulePath, module, StringComparison.OrdinalIgnoreCase) ||
                request.ApplicationTheme is not ("System" or "Light" or "Dark") || request.ApplicationLanguage is not ("en" or "ro" or "ru")) return Unconfirmed;

            byte[] der = ValidateSelection(request.Certificate);
            using var moduleFile = OpenVerifiedModule(module);
            using var provider = new Pkcs11Certificates([module], _ => throw new InvalidOperationException("Unexpected PIN request."));
            var candidate = MatchMiddlewareCertificate(der, provider.Enumerate(privateOnly: false, validated: false));
            using var consent = new ConsentBroker(new ServerOptions { ApplicationTheme = request.ApplicationTheme, ApplicationLanguage = request.ApplicationLanguage });
            provider.ChangePin(candidate, consent.RequestPinChange, CancellationToken.None);
            return Confirmed;
        }
        catch (OperationCanceledException) { return Cancelled; }
        catch (Exception) { return Unconfirmed; }
    }

    internal static byte[] ValidateSelection(CertificateModel selection)
    {
        if (selection.ProviderId?.StartsWith(Epass2003Certificates.ProviderPrefix, StringComparison.Ordinal) != true)
            throw new NotSupportedException("PIN changes through the bundled middleware require an independent ePass token.");
        if (!IsProvider(selection.ProviderId, Epass2003Certificates.ProviderPrefix) ||
            selection.CertificateBase64 is not { Length: > 0 and <= MaximumWorkerInputBytes } encoded)
            throw new ArgumentException("Select an independent ePass token certificate returned by this server.");

        byte[] der;
        try { der = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ArgumentException("The selected certificate is invalid."); }
        if (selection.CertificateId != Convert.ToHexString(SHA256.HashData(der)))
            throw new ArgumentException("The selected certificate identity is invalid.");

        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(der);
            if (!certificate.RawData.AsSpan().SequenceEqual(der)) throw new ArgumentException("The selected certificate is invalid.");
        }
        catch (CryptographicException) { throw new ArgumentException("The selected certificate is invalid."); }
        return der;
    }

    internal static CertificateModel MatchLiveCertificate(CertificateModel selection, byte[] der, IEnumerable<CertificateModel> candidates) =>
        RequireOne(candidates.Where(candidate => candidate.ProviderId == selection.ProviderId &&
            candidate.CertificateId == selection.CertificateId && MatchesDer(candidate, der)));

    internal static CertificateModel MatchMiddlewareCertificate(byte[] der, IEnumerable<CertificateModel> candidates)
    {
        var candidate = RequireOne(candidates.Where(candidate => IsProvider(candidate.ProviderId, MiddlewareProviderPrefix) && MatchesDer(candidate, der)));
        if (candidate.CertificateId is not { Length: > 0 } id || id.Length % 2 != 0 || !id.All(char.IsAsciiHexDigit))
            throw new TokenPinChangeException("The token certificate has an invalid middleware identity.");
        return candidate;
    }

    private static CertificateModel RequireOne(IEnumerable<CertificateModel> candidates)
    {
        var matches = candidates.Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new TokenPinChangeException("The selected token certificate is absent or ambiguous.");
    }

    private static bool MatchesDer(CertificateModel candidate, byte[] der)
    {
        if (candidate.CertificateBase64 is null) return false;
        try { return der.AsSpan().SequenceEqual(Convert.FromBase64String(candidate.CertificateBase64)); }
        catch (FormatException) { return false; }
    }

    private static bool IsProvider(string? id, string prefix) => id?.StartsWith(prefix, StringComparison.Ordinal) == true &&
        id.Length == prefix.Length + 64 && id.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789ABCDEFabcdef") < 0;

    private static string ModulePath(string directory) => Path.Combine(directory, "middleware", "eps2003csp11.dll");

    internal static FileStream OpenVerifiedModule(string path)
    {
        var module = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(module)) != ModuleSha256)
                throw new TokenPinChangeException("The bundled ePass middleware failed its integrity check.");
            return module;
        }
        catch { module.Dispose(); throw; }
    }

    private sealed record WorkerRequest(CertificateModel Certificate, string ModulePath, string ApplicationTheme, string ApplicationLanguage = "en");
}
