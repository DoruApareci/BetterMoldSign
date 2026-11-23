using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

[assembly: InternalsVisibleTo("BetterMoldSign.SelfTest")]

namespace BetterMoldSign.Core;

public static class WindowsCertificateManagement
{
    public static void Remove(CertificateModel selection, Func<X509Certificate2, bool> confirm, CancellationToken token)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
        Remove(selection, store.Certificates, confirm, store.Remove, token);
    }

    internal static void Remove(CertificateModel selection, X509Certificate2Collection installed,
        Func<X509Certificate2, bool> confirm, Action<X509Certificate2> remove, CancellationToken token)
    {
        try
        {
            if (selection.ProviderId != "MSCSP" || string.IsNullOrEmpty(selection.CertificateBase64))
                throw new ArgumentException("Select an installed Windows certificate.");
            byte[] der = Convert.FromBase64String(selection.CertificateBase64);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(der)), selection.CertificateId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The selected certificate fingerprint does not match its DER.");
            var matches = installed.Where(certificate => certificate.RawDataMemory.Span.SequenceEqual(der)).ToArray();
            if (matches.Length != 1) throw new CryptographicException("The installed certificate is absent or ambiguous.");
            token.ThrowIfCancellationRequested();
            if (!confirm(matches[0])) throw new OperationCanceledException();
            token.ThrowIfCancellationRequested();
            remove(matches[0]);
        }
        finally { foreach (var certificate in installed) certificate.Dispose(); }
    }
}
