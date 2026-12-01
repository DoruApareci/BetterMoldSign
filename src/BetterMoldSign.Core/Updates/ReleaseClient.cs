using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterMoldSign.Updates;

public sealed record AppRelease(Version Version, Uri DownloadUri, string Sha256, long Size, bool IsSetup = false)
{
    public string FileName => $"BetterMoldSign-{Version.ToString(3)}-win-x64" + (IsSetup ? "-setup.exe" : ".msi");
}

public sealed class ReleaseClient(HttpClient client)
{
    public const string Repository = "DoruApareci/BetterMoldSign";
    public static Uri ReleasesUri => new($"https://github.com/{Repository}/releases");
    public const long MaximumInstallerBytes = 1_073_741_824;

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    public static Version ParseVersion(string text)
    {
        if (!Regex.IsMatch(text, @"^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,4})$", RegexOptions.CultureInvariant)
            || !Version.TryParse(text, out var version) || version.Major > 255 || version.Minor > 255 || version.Build > 65535)
            throw new InvalidDataException("The release version is invalid.");
        return version;
    }

    public async Task<AppRelease?> FindUpdateAsync(Version current, CancellationToken token)
    {
        using var request = Request(new Uri($"https://api.github.com/repos/{Repository}/releases/latest"));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(await ReadLimitedAsync(stream, 1_048_576, token).ConfigureAwait(false), new JsonDocumentOptions { MaxDepth = 16 });
        var root = json.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!tag.StartsWith('v')) throw new InvalidDataException("The release tag is invalid.");
        var version = ParseVersion(tag[1..]);
        if (version <= new Version(current.Major, current.Minor, Math.Max(0, current.Build))) return null;
        string setupName = $"BetterMoldSign-{version.ToString(3)}-win-x64-setup.exe";
        bool isSetup = root.GetProperty("assets").EnumerateArray().Any(value => value.GetProperty("name").GetString() == setupName);
        string fileName = isSetup ? setupName : $"BetterMoldSign-{version.ToString(3)}-win-x64.msi";
        var assets = root.GetProperty("assets").EnumerateArray().Where(value => value.GetProperty("name").GetString() == fileName).ToArray();
        if (assets.Length != 1) throw new InvalidDataException("The release installer is missing or ambiguous.");
        var asset = assets[0];
        string digest = asset.GetProperty("digest").GetString() ?? "";
        if (!Regex.IsMatch(digest, "^sha256:[a-fA-F0-9]{64}$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("The release has no supported integrity digest.");
        long size = asset.GetProperty("size").GetInt64();
        if (size is <= 0 or > MaximumInstallerBytes) throw new InvalidDataException("The release installer size is invalid.");
        var expected = new Uri($"https://github.com/{Repository}/releases/download/{tag}/{fileName}");
        if (!Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var uri)
            || uri.AbsoluteUri != expected.AbsoluteUri) throw new InvalidDataException("The installer address does not match this release.");
        return new AppRelease(version, uri, digest[7..], size, isSetup);
    }

    public async Task<string> DownloadAsync(AppRelease release, string directory, CancellationToken token)
    {
        if (release.Size is <= 0 or > MaximumInstallerBytes || release.DownloadUri.AbsoluteUri !=
            $"https://github.com/{Repository}/releases/download/v{release.Version.ToString(3)}/{release.FileName}")
            throw new InvalidDataException("The installer download is invalid.");
        Directory.CreateDirectory(directory);
        string partial = Path.Combine(directory, release.FileName + ".partial");
        string destination = Path.Combine(directory, release.FileName);
        bool created = false;
        try
        {
            Uri uri = release.DownloadUri;
            for (int redirect = 0; redirect <= 5; redirect++)
            {
                using var request = Request(uri);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (redirect == 5 || response.Headers.Location is not { } location) throw new InvalidDataException("Too many installer redirects.");
                    uri = new Uri(uri, location);
                    if (!TrustedRedirect(uri, release.DownloadUri)) throw new InvalidDataException("The download redirected outside GitHub release storage.");
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } length && length != release.Size)
                    throw new InvalidDataException("The installer size does not match the release.");
                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, useAsync: true))
                {
                    created = true;
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    byte[] buffer = new byte[65_536]; long total = 0;
                    int count;
                    while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        total += count;
                        if (total > release.Size) throw new InvalidDataException("The installer exceeds its declared size.");
                        hash.AppendData(buffer, 0, count);
                        await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    }
                    if (total != release.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(release.Sha256)))
                        throw new InvalidDataException("The installer integrity check failed.");
                }
                File.Move(partial, destination);
                return destination;
            }
            throw new InvalidDataException("The installer download did not finish.");
        }
        finally { if (created && File.Exists(partial)) File.Delete(partial); }
    }

    private static bool TrustedRedirect(Uri uri, Uri original) => uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && uri.UserInfo.Length == 0
        && (uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com"
            || uri.Host == "github.com" && uri.AbsolutePath == original.AbsolutePath && uri.Query.Length == 0);

    private static HttpRequestMessage Request(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("BetterMoldSign");
        return request;
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream input, int limit, CancellationToken token)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[16_384]; int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("The release response is too large.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
