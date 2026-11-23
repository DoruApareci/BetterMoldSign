using System.Security.Cryptography;
using BetterMoldSign.Core;

internal static class Pkcs11Checks
{
    public static void Run()
    {
        int prompts = 0;
        using var provider = new Pkcs11Certificates([], _ => { prompts++; return "unused"; });
        if (provider.Enumerate(privateOnly: false, validated: false).Count != 0 || prompts != 0)
            throw new InvalidOperationException("An unconfigured token provider must stay empty and must not prompt.");
        CheckCancelledDiscoveryWaiter(provider);

        Rejects<ArgumentException>(() => new Pkcs11Certificates(["relative-provider.dll"], _ => ""));
        Rejects<ArgumentException>(() => new Pkcs11Certificates([""], _ => ""));
        Rejects<ArgumentException>(() => provider.Open(new CertificateModel { ProviderId = "MSCSP", CertificateId = "00" }));
        Rejects<CryptographicException>(() => provider.Open(new CertificateModel { ProviderId = "PKCS11:unknown:token", CertificateId = "00" }));
        Rejects<CryptographicException>(() => provider.Open(new CertificateModel { ProviderId = "PKCS11:unknown:token", CertificateId = "00" }));
        if (prompts != 0) throw new InvalidOperationException("Rejected token selections must not prompt for PIN.");

        string invalidModule = Path.Combine(AppContext.BaseDirectory, "invalid-provider-" + Guid.NewGuid().ToString("N") + ".dll");
        string missingModule = Path.Combine(AppContext.BaseDirectory, "missing-provider-" + Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllText(invalidModule, "This is synthetic test data, not a native module.");
        try
        {
            using var broken = new Pkcs11Certificates([missingModule, invalidModule], _ => { prompts++; return "unused"; });
            if (broken.DiscoveryErrors.Count != 1 || !broken.DiscoveryErrors[0].EndsWith(": FileNotFoundException", StringComparison.Ordinal))
                throw new InvalidOperationException("A missing module must be diagnosed without aborting the provider catalog.");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (broken.Enumerate(privateOnly: false, validated: false).Count != 0 || prompts != 0)
                    throw new InvalidOperationException("An unavailable module must not prevent other discovery or request a PIN.");
                var errors = broken.DiscoveryErrors;
                if (errors.Count != 2 || !errors[0].StartsWith(Path.GetFileName(missingModule) + $" ({IntPtr.Size * 8}-bit process): ", StringComparison.Ordinal) ||
                    !errors[1].StartsWith(Path.GetFileName(invalidModule) + $" ({IntPtr.Size * 8}-bit process): ", StringComparison.Ordinal) ||
                    errors.Any(e => e.Contains(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Module diagnostics must preserve missing-module errors, report remaining runtime errors, and reset each scan without full paths.");
            }
        }
        finally { File.Delete(invalidModule); }
    }

    private static void CheckCancelledDiscoveryWaiter(Pkcs11Certificates provider)
    {
        // Hold the provider gate directly so this check requires neither a native module nor a token.
        var gate = (SemaphoreSlim)typeof(Pkcs11Certificates).GetField("gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(provider)!;
        using var cancellation = new CancellationTokenSource();
        gate.Wait();
        try
        {
            Task waiting = Task.Run(() => provider.Enumerate(false, false, cancellation.Token));
            cancellation.Cancel();
            Rejects<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
            if (gate.CurrentCount != 0) throw new InvalidOperationException("Canceled discovery released another operation's provider gate.");
        }
        finally { gate.Release(); }
        if (provider.Enumerate(false, false).Count != 0)
            throw new InvalidOperationException("Canceled discovery damaged subsequent provider discovery.");
    }

    private static void Rejects<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
