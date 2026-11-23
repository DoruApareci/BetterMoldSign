using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using BetterMoldSign.Core;
using BetterMoldSign.Desktop;

internal static class DesktopChecks
{
    public static async Task Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "desktop-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await DraftDoesNotRedirectControl(directory);
            await InvalidSaveKeepsServerRunning(directory);
            await OperationsDoNotOverlap(directory);
            await TokenStateTracksLiveDiscovery(directory);
            await SavingSwitchesControlAfterStoppingOldEndpoint(directory);
            Console.WriteLine("Desktop controller checks passed using only fabricated HTTP replies and workspace settings.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task DraftDoesNotRedirectControl(string directory)
    {
        string path = WriteSettings(directory, "draft.json");
        string original = File.ReadAllText(path);
        bool stopped = false;
        var handler = new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/host/stop") { stopped = true; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)); }
            return Task.FromResult(stopped ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Reply(request, token: true));
        });
        using var client = new HttpClient(handler);
        await using var viewModel = new MainViewModel(path, client);
        await viewModel.RefreshCertificatesAsync();
        Check(viewModel.IsRunning && viewModel.HasLiveToken, "Live direct-token discovery must report a recognized token.");
        Check(handler.Requests.Any(request => request.Path == "/v1/certificates" && request.Query.Length == 0),
            "Manual refresh did not request foreground certificate discovery.");
        Check(viewModel.Certificates[0].Trust == "Not evaluated", "Unevaluated discovery must not claim chain failure.");
        viewModel.HttpPort = 29999;
        viewModel.CustomText = "An unsaved appearance draft";
        await viewModel.RefreshCertificatesAsync();
        Check(File.ReadAllText(path) == original, "Refresh persisted an unsaved settings draft.");
        Check(viewModel.HttpEndpoint.EndsWith(":19480", StringComparison.Ordinal), "Endpoint summary must describe the active listener.");
        await viewModel.StopAsync();
        Check(handler.Requests.All(request => request.Port == 19480), "Draft port edits redirected control away from the active listener.");
        Check(handler.Requests.Any(request => request.Path == "/v1/host/stop"), "Stop did not reach the saved listener.");
        Check(!viewModel.IsRunning && !viewModel.HasLiveToken, "Stopped host retained active-token state.");
        Check(viewModel.Error.Length == 0, "Successful stop reported an error.");
    }

    private static async Task InvalidSaveKeepsServerRunning(string directory)
    {
        string path = WriteSettings(directory, "invalid.json");
        string original = File.ReadAllText(path);
        var handler = new Handler((request, _) => Task.FromResult(Reply(request, token: false)));
        using var client = new HttpClient(handler);
        await using var viewModel = new MainViewModel(path, client);
        await viewModel.RefreshCertificatesAsync();
        Check(viewModel.IsRunning && !viewModel.HasLiveToken, "A Windows-store certificate must not imply connected token hardware.");
        Check(viewModel.BrowserReadiness.Contains("HTTPS", StringComparison.Ordinal), "Missing TLS must be visible in connection readiness.");
        viewModel.HttpPort = -1;
        await viewModel.SaveAndRestartAsync();
        Check(viewModel.IsRunning, "Invalid settings stopped the working server before validation.");
        Check(File.ReadAllText(path) == original, "Invalid settings replaced the saved configuration.");
        Check(!handler.Requests.Any(request => request.Path == "/v1/host/stop"), "Invalid Save sent a stop request.");
        Check(viewModel.Error.Length > 0, "Invalid Save must surface a useful error.");
    }

    private static async Task OperationsDoNotOverlap(string directory)
    {
        string path = WriteSettings(directory, "concurrency.json");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/host/status") { entered.TrySetResult(); await release.Task; }
            return Reply(request, token: false);
        });
        using var client = new HttpClient(handler);
        await using var viewModel = new MainViewModel(path, client);
        Task refresh = viewModel.RefreshCertificatesAsync();
        await entered.Task;
        try
        {
            Check(viewModel.IsBusy && !viewModel.SaveCommand.CanExecute(null), "Lifecycle buttons must be disabled during discovery.");
            await viewModel.StopAsync();
            Check(handler.Requests.Count == 1, "A second lifecycle operation overlapped active discovery.");
        }
        finally { release.TrySetResult(); }
        await refresh;
        Check(!viewModel.IsBusy, "Operation gate remained busy after refresh.");
    }

    private static string WriteSettings(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, JsonSerializer.Serialize(new { Signing = new ServerOptions { HttpPort = 19480, NativeApiKey = "synthetic-controller-key" } }));
        return path;
    }

    private static async Task SavingSwitchesControlAfterStoppingOldEndpoint(string directory)
    {
        string path = WriteSettings(directory, "apply.json");
        JsonObject root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["CustomSection"] = "preserve this";
        root["Signing"]!["VendorSetting"] = "preserve this too";
        File.WriteAllText(path, root.ToJsonString());
        bool oldStopped = false;
        var handler = new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/host/stop")
            {
                Check(request.RequestUri.Port == 19480, "Apply stopped the draft endpoint instead of the old listener.");
                oldStopped = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            }
            return Task.FromResult(oldStopped && request.RequestUri.Port == 19480
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Reply(request, token: false));
        });
        using var client = new HttpClient(handler);
        await using var viewModel = new MainViewModel(path, client);
        await viewModel.RefreshCertificatesAsync();
        viewModel.HttpPort = 19481;
        Check(viewModel.ThemePreference == "System", "Fresh theme preferences must follow Windows.");
        viewModel.ThemePreference = "Dark";
        await viewModel.SaveAndRestartAsync();
        Check(oldStopped && viewModel.IsRunning && viewModel.Error.Length == 0, "Apply failed to stop the old endpoint and attach to the new endpoint.");
        Check(viewModel.HttpEndpoint.EndsWith(":19481", StringComparison.Ordinal), "Applied endpoint was not updated after successful Save.");
        JsonObject saved = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Check(saved["Signing"]!["ApplicationTheme"]!.GetValue<string>() == "Dark", "Save did not persist the selected application theme.");
        Check(saved["CustomSection"]!.GetValue<string>() == "preserve this" && saved["Signing"]!["VendorSetting"]!.GetValue<string>() == "preserve this too", "Saving removed unrelated configuration fields.");
    }

    private static async Task TokenStateTracksLiveDiscovery(string directory)
    {
        string path = WriteSettings(directory, "token-state.json");
        int mode = 0;
        var handler = new Handler((request, _) => Task.FromResult(mode == 0
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : request.RequestUri!.AbsolutePath == "/v1/certificates" && mode == 3
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : Reply(request, token: mode is 1 or 4, tokenProviderId: mode == 4 ? "PCSC:EPASS2003:SYNTHETIC" : "PKCS11:SYNTHETIC")));
        using var client = new HttpClient(handler);
        await using var viewModel = new MainViewModel(path, client);
        await viewModel.RefreshServerStateAsync();
        Check(handler.Requests.Count == 1 && handler.Requests[0].Path == "/v1/host/status", "Stopped-state polling must only probe host status, without an offline provider process.");
        mode = 1;
        await viewModel.RefreshServerStateAsync();
        Check(viewModel.IsRunning && viewModel.HasLiveToken, "Standalone server startup and token presence were not discovered by polling.");
        mode = 2;
        await viewModel.RefreshServerStateAsync();
        Check(viewModel.IsRunning && !viewModel.HasLiveToken, "Removed token remained recognized after a new inventory without direct-token candidates.");
        mode = 4;
        await viewModel.RefreshServerStateAsync();
        Check(viewModel.HasLiveToken && !viewModel.ProviderStatus.Contains("Windows store only", StringComparison.Ordinal),
            "The reinserted native token was not recognized without PKCS#11 middleware.");
        Check(handler.Requests.Where(request => request.Path == "/v1/certificates").All(request => request.Query == "?passive=true"),
            "Tray polling requested foreground certificate discovery.");
        mode = 3;
        await viewModel.RefreshServerStateAsync();
        Check(!viewModel.HasLiveToken && viewModel.Error.Length > 0 && viewModel.Certificates.Count == 0, "Failed discovery left stale connected-token or certificate state.");
    }

    private static HttpResponseMessage Reply(HttpRequestMessage request, bool token, string tokenProviderId = "PKCS11:SYNTHETIC")
    {
        if (request.RequestUri!.AbsolutePath != "/v1/certificates") return new HttpResponseMessage(HttpStatusCode.OK);
        var certificates = new List<CertificateModel> { new() { CertificateName = "A synthetic Windows certificate", ProviderId = "MSCSP", Verified = -1 } };
        if (token) certificates.Add(new CertificateModel { CertificateName = "Synthetic token", ProviderId = tokenProviderId, Verified = -1 });
        int configuredModules = token && tokenProviderId.StartsWith("PKCS11:", StringComparison.Ordinal) ? 1 : 0;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new CertificateDiscoveryResult(certificates, "X86", configuredModules, [])))
        };
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<(int Port, string Path, string Query)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.Port, request.RequestUri.AbsolutePath, request.RequestUri.Query));
            return send(request, cancellationToken);
        }
    }
}
