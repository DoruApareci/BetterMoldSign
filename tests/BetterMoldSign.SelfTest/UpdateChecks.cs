using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterMoldSign.Updates;

internal static class UpdateChecks
{
    public static void Run()
    {
        Check(ReleaseClient.ParseVersion("0.1.3").ToString(3) == "0.1.3", "release version parsing");
        foreach (string invalid in new[] { "0.1", "v0.1.3", "256.1.0", "0.256.0", "0.1.65536", "01.2.3", "1.2.3-preview" })
        {
            try { ReleaseClient.ParseVersion(invalid); throw new InvalidOperationException("Invalid version accepted: " + invalid); }
            catch (InvalidDataException) { }
        }

        byte[] installer = "synthetic installer"u8.ToArray();
        string digest = Convert.ToHexString(SHA256.HashData(installer)).ToLowerInvariant();
        AppRelease release = FindRelease(installer, digest);
        Check(release.Version.ToString(3) == "0.2.0" && release.Size == installer.Length && release.Sha256 == digest,
            "latest release metadata");

        CheckMetadata(installer, digest);
        foreach (bool setup in new[] { false, true })
        {
            string packagePath = Path.Combine(Path.GetTempPath(), setup ? "test setup.exe" : "test installer.msi");
            string installDirectory = @"C:\Users\Example User\Programs\BetterMoldSign";
            var command = UpdateInstallation.InstallerCommand(packagePath, Path.GetTempPath(), installDirectory);
            Check(!command.UseShellExecute && (setup
                ? command.ArgumentList.Contains("/norestart") && command.ArgumentList.Contains("/passive") && command.FileName == packagePath && command.ArgumentList[^1] == "InstallFolder=" + installDirectory
                : command.ArgumentList.Count == 0 && command.Arguments.StartsWith($"/i \"{packagePath}\" /passive /norestart /log ", StringComparison.Ordinal)
                    && command.Arguments.EndsWith($" INSTALLFOLDER=\"{installDirectory}\"", StringComparison.Ordinal)), "safe MSI/setup handoff preserves paths and restart policy");
        }
        try
        {
            UpdateInstallation.InstallerCommand(@"C:\test.msi", Path.GetTempPath(), "C:\\bad\" REBOOT=Force");
            throw new InvalidOperationException("Invalid MSI property quoting accepted.");
        }
        catch (InvalidDataException) { }

        using (var cancelled = new CancellationTokenSource())
        using (var client = Client(false, [], api: true))
        {
            cancelled.Cancel();
            try
            {
                new ReleaseClient(client).FindUpdateAsync(new Version(0, 1, 3), cancelled.Token).GetAwaiter().GetResult();
                throw new InvalidOperationException("A cancelled update check completed.");
            }
            catch (OperationCanceledException) { }
        }

        string directory = Path.Combine(Path.GetTempPath(), "BetterMoldSign-update-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            string downloaded = new ReleaseClient(Client(redirect: true, installer)).DownloadAsync(release, directory, CancellationToken.None).GetAwaiter().GetResult();
            Check(File.ReadAllBytes(downloaded).SequenceEqual(installer), "trusted redirected installer download");
        }
        finally { TryDelete(directory); }

        directory = Path.Combine(Path.GetTempPath(), "BetterMoldSign-update-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            TryDownload(Client(redirect: false, installer), release, directory);
            throw new InvalidOperationException("Missing redirect accepted.");
        }
        catch (HttpRequestException) { }
        finally { TryDelete(directory); }

        directory = Path.Combine(Path.GetTempPath(), "BetterMoldSign-update-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            TryDownload(Client(redirect: true, installer, evilRedirect: true), release, directory);
            throw new InvalidOperationException("Untrusted redirect accepted.");
        }
        catch (InvalidDataException) { }
        finally { TryDelete(directory); }

        directory = Path.Combine(Path.GetTempPath(), "BetterMoldSign-update-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            TryDownload(Client(redirect: true, installer), release with { Sha256 = new string('0', 64) }, directory);
            throw new InvalidOperationException("Tampered installer digest accepted.");
        }
        catch (InvalidDataException) { Check(!Directory.GetFiles(directory).Any(), "a failed integrity check left installer data behind"); }
        finally { TryDelete(directory); }

        directory = Path.Combine(Path.GetTempPath(), "BetterMoldSign-update-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string existing = Path.Combine(directory, release.FileName + ".partial");
        File.WriteAllText(existing, "existing data");
        try
        {
            TryDownload(Client(redirect: true, installer), release, directory);
            throw new InvalidOperationException("An existing partial file was overwritten.");
        }
        catch (IOException) { Check(File.ReadAllText(existing) == "existing data", "a failed download removed a pre-existing file"); }
        finally { TryDelete(directory); }

        directory = Path.Combine(Path.GetTempPath(), "BetterMoldSign-update-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            TryDownload(Client(redirect: true, [.. installer, (byte)'x']), release, directory);
            throw new InvalidOperationException("Wrong installer size accepted.");
        }
        catch (InvalidDataException) { }
        finally { TryDelete(directory); }

        Console.WriteLine("Update release checks passed.");
    }

    private static void CheckMetadata(byte[] installer, string digest)
    {
        var template = new System.Text.Json.Nodes.JsonObject
        {
            ["draft"] = false, ["prerelease"] = false, ["tag_name"] = "v0.2.0",
            ["assets"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = "BetterMoldSign-0.2.0-win-x64.msi", ["digest"] = "sha256:" + digest, ["size"] = installer.Length,
                ["browser_download_url"] = $"https://github.com/{ReleaseClient.Repository}/releases/download/v0.2.0/BetterMoldSign-0.2.0-win-x64.msi"
            })
        };
        foreach (string field in new[] { "digest", "size", "browser_download_url", "name" })
        {
            var json = template.DeepClone();
            json["assets"]![0]![field] = field switch
            {
                "digest" => System.Text.Json.Nodes.JsonValue.Create("md5:invalid"),
                "size" => System.Text.Json.Nodes.JsonValue.Create(ReleaseClient.MaximumInstallerBytes + 1),
                "browser_download_url" => System.Text.Json.Nodes.JsonValue.Create("https://github.com/another/repo/releases/download/v0.2.0/installer.msi"),
                _ => System.Text.Json.Nodes.JsonValue.Create("wrong.msi")
            };
            using var client = Client(false, Encoding.UTF8.GetBytes(json.ToJsonString()), api: true);
            try
            {
                new ReleaseClient(client).FindUpdateAsync(new Version(0, 1, 3), CancellationToken.None).GetAwaiter().GetResult();
                throw new InvalidOperationException("Invalid release asset accepted: " + field);
            }
            catch (InvalidDataException) { }
        }
        foreach (string field in new[] { "draft", "prerelease" })
        {
            var json = template.DeepClone(); json[field] = true;
            using var client = Client(false, Encoding.UTF8.GetBytes(json.ToJsonString()), api: true);
            Check(new ReleaseClient(client).FindUpdateAsync(new Version(0, 1, 3), CancellationToken.None).GetAwaiter().GetResult() is null, "draft/prerelease offered automatically");
        }
        using var current = Client(false, Encoding.UTF8.GetBytes(template.ToJsonString()), api: true);
        Check(new ReleaseClient(current).FindUpdateAsync(new Version(0, 3, 0), CancellationToken.None).GetAwaiter().GetResult() is null, "an older release was offered as an update");

        var setup = template.DeepClone();
        var setupAsset = setup["assets"]![0]!.DeepClone();
        setupAsset["name"] = "BetterMoldSign-0.2.0-win-x64-setup.exe";
        setupAsset["browser_download_url"] = $"https://github.com/{ReleaseClient.Repository}/releases/download/v0.2.0/BetterMoldSign-0.2.0-win-x64-setup.exe";
        setup["assets"]!.AsArray().Add(setupAsset);
        using var setupClient = Client(false, Encoding.UTF8.GetBytes(setup.ToJsonString()), api: true);
        var chosen = new ReleaseClient(setupClient).FindUpdateAsync(new Version(0, 1, 10), CancellationToken.None).GetAwaiter().GetResult();
        Check(chosen is { IsSetup: true } && chosen.FileName == "BetterMoldSign-0.2.0-win-x64-setup.exe", "prefer prerequisite-aware setup over legacy MSI");
        string directory = Path.Combine(Path.GetTempPath(), "BetterMoldSign-setup-download-" + Guid.NewGuid().ToString("N"));
        try { Check(File.ReadAllBytes(new ReleaseClient(Client(true, installer)).DownloadAsync(chosen!, directory, CancellationToken.None).GetAwaiter().GetResult()).SequenceEqual(installer), "setup download with release integrity verification"); }
        finally { TryDelete(directory); }
        foreach (bool duplicate in new[] { false, true })
        {
            var invalid = setup.DeepClone();
            if (duplicate) invalid["assets"]!.AsArray().Add(setupAsset.DeepClone());
            else invalid["assets"]![1]!["digest"] = "md5:invalid";
            using var invalidClient = Client(false, Encoding.UTF8.GetBytes(invalid.ToJsonString()), api: true);
            try
            {
                new ReleaseClient(invalidClient).FindUpdateAsync(new Version(0, 1, 10), CancellationToken.None).GetAwaiter().GetResult();
                throw new InvalidOperationException("Invalid or ambiguous setup silently fell back to MSI.");
            }
            catch (InvalidDataException) { }
        }
    }

    private static AppRelease FindRelease(byte[] installer, string digest)
    {
        string json = JsonSerializer.Serialize(new
        {
            draft = false,
            prerelease = false,
            tag_name = "v0.2.0",
            assets = new[]
            {
                new
                {
                    name = "BetterMoldSign-0.2.0-win-x64.msi",
                    digest = "sha256:" + digest,
                    size = installer.Length,
                    browser_download_url = $"https://github.com/{ReleaseClient.Repository}/releases/download/v0.2.0/BetterMoldSign-0.2.0-win-x64.msi"
                }
            }
        });
        return new ReleaseClient(Client(redirect: false, Encoding.UTF8.GetBytes(json), api: true))
            .FindUpdateAsync(new Version(0, 1, 3), CancellationToken.None).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("Expected release was not found.");
    }

    private static void TryDownload(HttpClient client, AppRelease release, string directory) =>
        new ReleaseClient(client).DownloadAsync(release, directory, CancellationToken.None).GetAwaiter().GetResult();

    private static HttpClient Client(bool redirect, byte[] content, bool api = false, bool evilRedirect = false) =>
        new(new FakeHandler(redirect, content, api, evilRedirect));

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Update check failed: " + message);
    }

    private sealed class FakeHandler(bool redirect, byte[] content, bool api, bool evilRedirect) : HttpMessageHandler
    {
        private bool responded;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Check(request.Headers.Authorization is null && !request.Headers.Contains("Cookie"), "a release request carried credentials");
            if (api) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content),
                RequestMessage = request
            });
            if (!redirect) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            if (responded) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content),
                RequestMessage = request
            });

            responded = true;
            var location = evilRedirect
                ? new Uri("https://example.com/BetterMoldSign.msi")
                : new Uri("https://release-assets.githubusercontent.com/packages/BetterMoldSign.msi");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = location }, RequestMessage = request });
        }
    }
}
