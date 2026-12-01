using BetterMoldSign.Core;
using System.IO;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Server;

internal sealed class SigningUsageHistory(ILogger<SigningUsageHistory> logger, ProfileDatabase? database = null)
{
    internal byte[] Run(X509Certificate2 certificate, string? providerId, string owner, UsageKind kind, string? profileName, Func<byte[]> work)
    {
        if (database is null) return work();
        string scope = owner.StartsWith("native:", StringComparison.Ordinal) ? "Local application"
            : new Uri(owner, UriKind.Absolute).GetLeftPart(UriPartial.Authority);
        string provider = providerId?.StartsWith(Epass2003Certificates.ProviderPrefix, StringComparison.Ordinal) == true ? "STISC USB token"
            : WindowsCertificates.IsDirectTokenProvider(providerId) ? "USB token / card" : "Windows CSP / CNG";
        // Persist before touching the key. A later history-write failure must never invite a duplicate signature.
        long id = database.BeginUsage(DateTimeOffset.UtcNow, kind, scope, certificate.GetCertHashString(HashAlgorithmName.SHA256),
            certificate.GetNameInfo(X509NameType.SimpleName, false), certificate.GetNameInfo(X509NameType.SimpleName, true), provider, profileName);
        try
        {
            byte[] result = work();
            Finish(UsageResult.Signed);
            return result;
        }
        catch (OperationCanceledException) { Finish(UsageResult.Canceled); throw; }
        catch { Finish(UsageResult.Failed); throw; }

        void Finish(UsageResult result)
        {
            try { database.CompleteUsage(id, result); }
            catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning("Could not update usage history entry {HistoryId}; its outcome remains unconfirmed.", id);
            }
        }
    }
}
