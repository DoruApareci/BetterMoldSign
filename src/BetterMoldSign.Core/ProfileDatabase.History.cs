using Microsoft.Data.Sqlite;

namespace BetterMoldSign.Core;

public enum UsageKind { Authentication, DocumentSigning, HashSigning }
public enum UsageResult { Started, Signed, Canceled, Failed }

public sealed record UsageHistoryEntry(long Id, DateTimeOffset TimeUtc, UsageKind Kind, string Scope,
    string CertificateSha256, string CertificateName, string IssuerName, string ProviderName, string? ProfileName, UsageResult Result);

public sealed partial class ProfileDatabase
{
    public long BeginUsage(DateTimeOffset time, UsageKind kind, string scope, string certificateSha256,
        string certificateName, string issuerName, string providerName, string? profileName)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (certificateSha256 is not { Length: 64 } || certificateSha256.Any(value => !Uri.IsHexDigit(value)))
            throw new ArgumentException("A certificate SHA-256 is required.", nameof(certificateSha256));
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO usage_history(occurred_utc,kind,scope,certificate_sha256,certificate_name,issuer_name,provider_name,profile_name,result)
            VALUES($time,$kind,$scope,$sha,$name,$issuer,$provider,$profile,0);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$time", time.UtcTicks);
        command.Parameters.AddWithValue("$kind", (int)kind);
        command.Parameters.AddWithValue("$scope", Bounded(scope, 2048));
        command.Parameters.AddWithValue("$sha", certificateSha256.ToUpperInvariant());
        command.Parameters.AddWithValue("$name", Bounded(certificateName, 512));
        command.Parameters.AddWithValue("$issuer", Bounded(issuerName, 512));
        command.Parameters.AddWithValue("$provider", Bounded(providerName, 512));
        command.Parameters.AddWithValue("$profile", profileName is null ? DBNull.Value : Bounded(profileName, 256));
        return (long)command.ExecuteScalar()!;
    }

    public void CompleteUsage(long id, UsageResult result)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        if (!Enum.IsDefined(result) || result == UsageResult.Started) throw new ArgumentOutOfRangeException(nameof(result));
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "UPDATE usage_history SET result=$result WHERE id=$id AND result=0";
        command.Parameters.AddWithValue("$result", (int)result); command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The usage entry is missing or already completed.");
    }

    public IReadOnlyList<UsageHistoryEntry> GetUsageHistory(DateTimeOffset? start = null, DateTimeOffset? end = null,
        UsageHistoryEntry? before = null, int limit = 100)
    {
        if (start >= end) throw new ArgumentException("The end date must follow the start date.");
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,occurred_utc,kind,scope,certificate_sha256,certificate_name,issuer_name,provider_name,profile_name,result
            FROM usage_history WHERE occurred_utc >= $start AND occurred_utc < $end
                AND (occurred_utc,id) < ($beforeTime,$beforeId)
            ORDER BY occurred_utc DESC,id DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$start", start?.UtcTicks ?? 0);
        command.Parameters.AddWithValue("$end", end?.UtcTicks ?? long.MaxValue);
        command.Parameters.AddWithValue("$beforeTime", before?.TimeUtc.UtcTicks ?? long.MaxValue);
        command.Parameters.AddWithValue("$beforeId", before?.Id ?? long.MaxValue);
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader(); var entries = new List<UsageHistoryEntry>();
        while (reader.Read()) entries.Add(new(reader.GetInt64(0), new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero),
            (UsageKind)reader.GetInt32(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
            reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), (UsageResult)reader.GetInt32(9)));
        return entries;
    }

    private static string Bounded(string value, int length)
    {
        ArgumentNullException.ThrowIfNull(value);
        string text = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > length ? text[..length] : text;
    }
}
