using System.Net;
using System.Security.Cryptography;
using System.Text;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

public sealed class LocalRequestPolicy
{
    private readonly ServerOptions options;
    private readonly HashSet<string> origins;

    public LocalRequestPolicy(ServerOptions options)
    {
        this.options = options;
        origins = new HashSet<string>(StringComparer.Ordinal);
        foreach (string origin in options.AllowedOrigins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.GetLeftPart(UriPartial.Authority) != origin || !string.IsNullOrEmpty(uri.UserInfo))
                throw new InvalidOperationException("AllowedOrigins must contain exact HTTPS origins without paths or wildcards.");
            origins.Add(origin);
        }
    }

    public bool IsLocal(HttpContext context)
    {
        string host = context.Request.Host.Host;
        return context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote) &&
            (host.Equals("localhost.cts.md", StringComparison.OrdinalIgnoreCase) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
             || host is "127.0.0.1" or "[::1]" or "::1");
    }

    public string? Owner(HttpRequest request)
    {
        if (request.Headers.TryGetValue("Origin", out var origin))
            return origin.Count == 1 && origins.Contains(origin.ToString()) ? origin.ToString() : null;
        if (string.IsNullOrEmpty(options.NativeApiKey)) return null;
        string expected = "Bearer " + options.NativeApiKey;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString()), Encoding.UTF8.GetBytes(expected))
            ? "native:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.NativeApiKey))) : null;
    }

    public bool IsAllowedOrigin(string origin) => origins.Contains(origin);
}
