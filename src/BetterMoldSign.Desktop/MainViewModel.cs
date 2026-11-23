using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using BetterMoldSign.Core;

namespace BetterMoldSign.Desktop;

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly HttpClient DefaultHttpClient = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient httpClient;
    private readonly string settingsPath;
    private ServerOptions savedSettings;
    private ServerOptions? activeSettings;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private bool busy;
    private bool disposed;
    private Process? serverProcess;
    private bool running;
    private string status = "Stopped";
    private string error = "";
    private string modulesText;
    private string providerStatus = "Provider discovery has not run.";
    private string discoveryErrors = "";

    public MainViewModel(string? settingsPath = null, HttpClient? httpClient = null)
    {
        this.settingsPath = settingsPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterMoldSign", "settings.json");
        this.httpClient = httpClient ?? DefaultHttpClient;
        Settings = LoadSettings(this.settingsPath);
        Settings.PdfSignatureAppearance ??= new();
        bool needsKey = string.IsNullOrWhiteSpace(Settings.NativeApiKey);
        if (needsKey) Settings.NativeApiKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        if (!File.Exists(this.settingsPath)) PortalSetup.Prepare(Settings, this.settingsPath);
        savedSettings = Copy(Settings);
        if (!File.Exists(this.settingsPath) || needsKey) PersistSettings(savedSettings);
        modulesText = string.Join(Environment.NewLine, Settings.Pkcs11Modules);
        StartCommand = new AsyncUiCommand(StartAsync, () => !busy && !running);
        StopCommand = new AsyncUiCommand(StopAsync, () => !busy && running);
        RefreshCommand = new AsyncUiCommand(RefreshCertificatesAsync, () => !busy);
        SaveCommand = new AsyncUiCommand(SaveAndRestartAsync, () => !busy);
        PreparePortalSetupCommand = new AsyncUiCommand(PreparePortalSetupAsync, () => !busy && !running);
        ThemeManager.Apply(Settings.ApplicationTheme);
        RefreshPortalCertificate();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ServerOptions Settings { get; }
    public ObservableCollection<CertificateRow> Certificates { get; } = [];
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand PreparePortalSetupCommand { get; }
    public string ThemePreference
    {
        get => Settings.ApplicationTheme;
        set
        {
            if (value is not ("System" or "Light" or "Dark") || value == Settings.ApplicationTheme) return;
            Settings.ApplicationTheme = value;
            ThemeManager.Apply(value);
            Changed();
        }
    }
    public string PortalSetupStatus { get; private set; } = "Prepare localhost HTTPS, then approve trust for its exact certificate.";
    public string PortalCertificateFingerprint { get; private set; } = "";
    public bool CanTrustPortalCertificate => !IsBusy && !IsRunning && PortalCertificateFingerprint.Length > 0;
    public string PortalCompatibilityStatus => "MSign: an earlier controlled signing/verification test passed. MPass: authentication acceptance remains unresolved; setup alone cannot certify it.";
    public string SettingsPath => settingsPath;
    public bool IsRunning { get => running; private set { running = value; Changed(); Changed(nameof(ServerStatusBrush)); Changed(nameof(BrowserReadiness)); Changed(nameof(CanTrustPortalCertificate)); RefreshCommands(); } }
    public bool IsBusy { get => busy; private set { busy = value; Changed(); Changed(nameof(CanTrustPortalCertificate)); RefreshCommands(); } }
    public string Status { get => status; private set { status = value; Changed(); } }
    public string Error { get => error; private set { error = value; Changed(); } }
    public string ServerStatusBrush => IsRunning ? "#16805D" : "#6B7280";
    public string ProviderStatus { get => providerStatus; private set { providerStatus = value; Changed(); } }
    public string DiscoveryErrors { get => discoveryErrors; private set { discoveryErrors = value; Changed(); } }
    public string Pkcs11ModulesText { get => modulesText; set { modulesText = value; Changed(); } }
    public int HttpPort { get => Settings.HttpPort; set { Settings.HttpPort = value; Changed(); } }
    public int HttpsPort { get => Settings.HttpsPort; set { Settings.HttpsPort = value; Changed(); } }
    public string TlsCertificatePath { get => Settings.TlsCertificatePath ?? ""; set { Settings.TlsCertificatePath = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Changed(); } }
    public string TimestampUrl { get => Settings.TimestampUrl ?? ""; set { Settings.TimestampUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Changed(); } }
    private ServerOptions ConnectionSettings => activeSettings ?? savedSettings;
    public string HttpEndpoint => ConnectionSettings.HttpPort == 0 ? "HTTP disabled" : $"http://127.0.0.1:{ConnectionSettings.HttpPort}";
    public string HttpsEndpoint => string.IsNullOrWhiteSpace(ConnectionSettings.TlsCertificatePath) ? "TLS not configured" : $"https://localhost.cts.md:{ConnectionSettings.HttpsPort}";
    public string BrowserReadiness => !IsRunning ? "Server stopped. Start it before opening MSign or MPass."
        : string.IsNullOrWhiteSpace(ConnectionSettings.TlsCertificatePath) ? "MSign cannot connect: HTTPS needs a localhost.cts.md certificate in Server settings."
        : ConnectionSettings.HttpsPort != 18443 ? "MSign expects HTTPS port 18443. The current listener uses a development port."
        : "HTTPS configured on the MSign/MPass port. Check certificate trust in Browser integration before retrying the portal.";

    public PdfSignatureAppearanceOptions Appearance => Settings.PdfSignatureAppearance;
    public bool AppearanceEnabled { get => Appearance.Enabled; set { Appearance.Enabled = value; Changed(); RefreshStampPreview(); } }
    public bool ShowSignerName { get => Appearance.ShowSignerName; set { Appearance.ShowSignerName = value; Changed(); RefreshStampPreview(); } }
    public bool ShowSignedDate { get => Appearance.ShowSignedDate; set { Appearance.ShowSignedDate = value; Changed(); RefreshStampPreview(); } }
    public bool ShowIssuer { get => Appearance.ShowIssuer; set { Appearance.ShowIssuer = value; Changed(); RefreshStampPreview(); } }
    public string CustomText
    {
        get => Appearance.CustomText;
        set
        {
            Appearance.CustomText = value;
            if (Appearance.TextFields is { } rows)
            {
                var row = rows.FirstOrDefault(item => item.Key.Length == 0 && !item.Boxed);
                if (row is null) rows.Add(new() { Position = Enumerable.Range(1, 32).First(index => rows.All(item => item.Position != index)), Value = value });
                else row.Value = value;
            }
            Changed(); RefreshStampPreview();
        }
    }
    public string BackgroundColor { get => Appearance.BackgroundColor; set { Appearance.BackgroundColor = value; Changed(); RefreshStampPreview(); } }
    public string BorderColor { get => Appearance.BorderColor; set { Appearance.BorderColor = value; Changed(); RefreshStampPreview(); } }
    public string TextColor { get => Appearance.TextColor; set { Appearance.TextColor = value; Changed(); RefreshStampPreview(); } }
    public double FontSize { get => Appearance.FontSize; set { Appearance.FontSize = Clamp(value, 5, 22); Changed(); RefreshStampPreview(); } }
    public string LogoImagePath { get => Appearance.LogoImagePath ?? ""; set { Appearance.LogoImagePath = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Changed(); RefreshStampPreview(); } }
    public string DefaultPageNumber { get => Appearance.PageNumber.ToString(System.Globalization.CultureInfo.InvariantCulture); set { if (int.TryParse(value, out int page) && page >= -1 && page != 0) Appearance.PageNumber = page; Changed(); } }
    public double StampLeftPercent { get => Appearance.X * 100; set { Appearance.X = Clamp(value / 100, 0, 1 - Appearance.Width); Changed(); RefreshStampPreview(); } }
    public double StampTopPercent { get => Appearance.Y * 100; set { Appearance.Y = Clamp(value / 100, 0, 1 - Appearance.Height); Changed(); RefreshStampPreview(); } }
    public double StampWidthPercent { get => Appearance.Width * 100; set { Appearance.WidthMillimetres = Appearance.HeightMillimetres = null; Appearance.Width = Clamp(value / 100, 0.1, 1 - Appearance.X); Changed(); RefreshStampPreview(); } }
    public double StampHeightPercent { get => Appearance.Height * 100; set { Appearance.WidthMillimetres = Appearance.HeightMillimetres = null; Appearance.Height = Clamp(value / 100, 0.05, 1 - Appearance.Y); Changed(); RefreshStampPreview(); } }
    public double StampLeft => Appearance.X * 420;
    public double StampTop => Appearance.Y * 594;
    public double StampWidth => Appearance.Width * 420;
    public double StampHeight => Appearance.Height * 594;
    public string AppearanceText => Appearance.FormatText("Sample User", "Example Issuer", DateTimeOffset.Now);

    public void MoveStamp(double deltaX, double deltaY)
    {
        Appearance.X = Clamp(Appearance.X + deltaX / 420, 0, 1 - Appearance.Width);
        Appearance.Y = Clamp(Appearance.Y + deltaY / 594, 0, 1 - Appearance.Height);
        Changed(nameof(StampLeftPercent)); Changed(nameof(StampTopPercent)); RefreshStampPreview();
    }

    public bool HasLiveToken { get; private set; }
    public Task RefreshCertificatesAsync() => RunOperationAsync(() => RefreshCoreAsync(), "Certificate discovery failed");
    public Task RefreshServerStateAsync() => RunOperationAsync(async () =>
    {
        if (IsRunning || await HasManagementAsync(ConnectionSettings)) await RefreshCoreAsync(passive: true);
    }, "Server state refresh failed");
    public Task StartAsync() => RunOperationAsync(StartCoreAsync, "The local server could not start");
    public Task StopAsync() => RunOperationAsync(StopCoreAsync, "The local server could not stop");
    public Task SaveAndRestartAsync() => RunOperationAsync(async () =>
    {
        ServerOptions next = Copy(Settings);
        next.Pkcs11Modules = Pkcs11ModulesText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        next.Validate();
        bool restart = IsRunning;
        if (restart) await StopCoreAsync();
        await Task.Run(() => PersistSettings(next));
        savedSettings = next;
        Settings.Pkcs11Modules = next.Pkcs11Modules.ToArray();
        ConnectionChanged();
        RefreshPortalCertificate();
        if (restart) await StartCoreAsync();
        else { Status = "Settings saved"; await RefreshCoreAsync(); }
    }, "Settings could not be saved");

    public Task PreparePortalSetupAsync() => RunOperationAsync(async () =>
    {
        if (IsRunning) throw new InvalidOperationException("Stop the replacement server before preparing browser integration.");
        ServerOptions next = Copy(savedSettings);
        await Task.Run(() => PortalSetup.Prepare(next, settingsPath));
        next.Validate();
        await Task.Run(() => PersistSettings(next));
        savedSettings = next;
        Settings.HttpPort = next.HttpPort;
        Settings.HttpsPort = next.HttpsPort;
        Settings.TlsCertificatePath = next.TlsCertificatePath;
        Settings.TlsCertificatePassword = next.TlsCertificatePassword;
        Settings.ManagedTlsCertificateSha256 = next.ManagedTlsCertificateSha256;
        Settings.Pkcs11Modules = next.Pkcs11Modules.ToArray();
        Pkcs11ModulesText = string.Join(Environment.NewLine, next.Pkcs11Modules);
        Changed(nameof(HttpPort)); Changed(nameof(HttpsPort)); Changed(nameof(TlsCertificatePath));
        ConnectionChanged();
        RefreshPortalCertificate();
        Status = "Browser settings prepared. Review the certificate trust step, then start the server.";
    }, "Browser setup failed");

    public PortalCertificateInfo GetPortalCertificateInfo() => PortalSetup.Inspect(savedSettings);

    public Task TrustPortalCertificateAsync(string approvedSha256) => RunOperationAsync(() =>
    {
        if (IsRunning) throw new InvalidOperationException("Stop the replacement server before changing its certificate trust.");
        PortalSetup.Trust(savedSettings, approvedSha256);
        RefreshPortalCertificate();
        return Task.CompletedTask;
    }, "Certificate trust failed");

    private void RefreshPortalCertificate()
    {
        PortalCertificateFingerprint = "";
        if (string.IsNullOrWhiteSpace(savedSettings.ManagedTlsCertificateSha256))
            PortalSetupStatus = string.IsNullOrWhiteSpace(savedSettings.TlsCertificatePath)
                ? "One-time setup required: prepare localhost HTTPS and installed middleware, then approve certificate trust."
                : "A custom TLS certificate is configured. Its trust is managed by its issuer or your administrator.";
        else
        {
            try
            {
                PortalCertificateInfo info = GetPortalCertificateInfo();
                PortalCertificateFingerprint = info.Sha256;
                PortalSetupStatus = info.Trusted ? $"The app's localhost certificate is trusted for this Windows user; expires {info.ExpiresUtc:yyyy-MM-dd}."
                    : $"Review and trust this app's localhost certificate; expires {info.ExpiresUtc:yyyy-MM-dd}.";
            }
            catch (Exception ex) { PortalSetupStatus = ex.Message; }
        }
        Changed(nameof(PortalSetupStatus)); Changed(nameof(PortalCertificateFingerprint)); Changed(nameof(CanTrustPortalCertificate));
    }

    private async Task RunOperationAsync(Func<Task> action, string failure)
    {
        if (disposed || !await operationGate.WaitAsync(0)) return;
        IsBusy = true;
        Error = "";
        try { await action(); }
        catch (Exception ex) { Error = $"{failure}: {ex.Message}"; }
        finally { IsBusy = false; operationGate.Release(); }
    }

    private async Task RefreshCoreAsync(bool passive = false)
    {
        try { await ReadDiscoveryAsync(passive); }
        catch
        {
            HasLiveToken = false;
            Changed(nameof(HasLiveToken));
            Certificates.Clear();
            ProviderStatus = "Discovery unavailable. Reconnect the device and check its provider configuration.";
            throw;
        }
    }

    private async Task ReadDiscoveryAsync(bool passive)
    {
        ServerOptions connection = ConnectionSettings;
        bool managed = await HasManagementAsync(connection);
        CertificateDiscoveryResult discovery;
        if (managed)
        {
            activeSettings ??= Copy(connection);
            IsRunning = true;
            Status = $"Running • {HttpEndpoint}";
            string path = passive ? "/v1/certificates?passive=true" : "/v1/certificates";
            using HttpResponseMessage? response = await SendAsync(connection, HttpMethod.Get, path, TimeSpan.FromSeconds(30));
            if (response is null || !response.IsSuccessStatusCode)
                throw new InvalidOperationException("The server is running, but its certificate list is unavailable. Check the configured providers.");
            discovery = JsonSerializer.Deserialize<CertificateDiscoveryResult>(await response.Content.ReadAsStringAsync(), JsonOptions)
                ?? throw new InvalidOperationException("The server returned an empty discovery response.");
        }
        else
        {
            if (serverProcess is { HasExited: false })
                throw new InvalidOperationException("The server process is active but its management endpoint is unavailable. Keep its saved port, key and TLS configuration until it stops.");
            IsRunning = false;
            activeSettings = null;
            HasLiveToken = false;
            Changed(nameof(HasLiveToken));
            if (await HasHelloAsync(connection))
            {
                Certificates.Clear();
                Status = "Another local signing server is active";
                ProviderStatus = "The active listener does not accept this controller's key.";
                DiscoveryErrors = "Use the same saved settings for both apps. Close original MoldSign explicitly before using its ports.";
                return;
            }
            if (passive)
            {
                Certificates.Clear();
                Status = "Stopped";
                ProviderStatus = "Refresh to discover installed certificates.";
                DiscoveryErrors = "";
                ConnectionChanged();
                return;
            }
            discovery = await RunCertificateDiscoveryAsync();
        }
        Certificates.Clear();
        foreach (CertificateModel certificate in discovery.Certificates.OrderBy(c => c.CertificateName, StringComparer.CurrentCultureIgnoreCase))
            Certificates.Add(new CertificateRow(certificate.CertificateName ?? certificate.Label ?? "Certificate", certificate.ProviderId ?? "Unknown provider",
                certificate.KeyAvailability ?? (certificate.PrivateKeyPresent ? "available" : "unconfirmed"),
                certificate.Verified switch { -1 => "Not evaluated", 0 => "Trusted by Windows", 1 => "Expired / not valid yet", 2 => "Revoked", 3 => "Revocation unavailable", _ => "Not trusted" }, certificate.Label ?? ""));
        HasLiveToken = IsRunning && discovery.Certificates.Any(c => WindowsCertificates.IsDirectTokenProvider(c.ProviderId));
        Changed(nameof(HasLiveToken));
        ProviderStatus = $"{discovery.ProcessArchitecture} server • {discovery.ConfiguredPkcs11Modules} PKCS#11 modules • {Certificates.Count} certificates";
        DiscoveryErrors = string.Join(Environment.NewLine, discovery.DiscoveryErrors);
        if (!IsRunning) Status = $"Stopped • {Certificates.Count} certificates found";
        ConnectionChanged();
    }

    private async Task StartCoreAsync()
    {
        if (await HasManagementAsync(ConnectionSettings))
        {
            activeSettings ??= Copy(ConnectionSettings);
            IsRunning = true;
            await RefreshCoreAsync();
            return;
        }
        savedSettings.Validate();
        if (await HasHelloAsync(savedSettings))
            throw new InvalidOperationException("Another signing server uses the configured port. Stop it explicitly or save unused development ports.");
        if (serverProcess is { HasExited: false })
            throw new InvalidOperationException("A server process already started but its management endpoint is unreachable.");
        serverProcess?.Dispose();
        ProcessStartInfo start = CreateServerStartInfo();
        start.ArgumentList.Add("--quiet");
        start.ArgumentList.Add("--settings");
        start.ArgumentList.Add(settingsPath);
        serverProcess = Process.Start(start) ?? throw new InvalidOperationException("The server process could not be started.");
        try
        {
            for (int attempt = 0; attempt < 40; attempt++)
            {
                if (serverProcess.HasExited)
                    throw new InvalidOperationException($"The server exited during startup (code {serverProcess.ExitCode}). Check saved settings and port availability.");
                if (await HasManagementAsync(savedSettings))
                {
                    activeSettings = Copy(savedSettings);
                    IsRunning = true;
                    ConnectionChanged();
                    await RefreshCoreAsync();
                    return;
                }
                await Task.Delay(250);
            }
            throw new TimeoutException("The server started but its management endpoint is unreachable. Check TLS trust and saved listener ports.");
        }
        catch
        {
            // Only this newly launched process is terminated after failed startup.
            if (!IsRunning && !serverProcess.HasExited) { serverProcess.Kill(); await serverProcess.WaitForExitAsync(); }
            if (!IsRunning) { serverProcess.Dispose(); serverProcess = null; Status = "Stopped"; }
            throw;
        }
    }

    private async Task StopCoreAsync()
    {
        ServerOptions connection = ConnectionSettings;
        using HttpResponseMessage? response = await SendAsync(connection, HttpMethod.Post, "/v1/host/stop", TimeSpan.FromSeconds(3));
        if (response is null || !response.IsSuccessStatusCode)
            throw new InvalidOperationException("The server did not accept the stop request. Its saved endpoint and native key must remain available.");
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (!await HasManagementAsync(connection))
            {
                if (serverProcess is { HasExited: false })
                    await serverProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                serverProcess?.Dispose();
                serverProcess = null;
                activeSettings = null;
                IsRunning = false;
                HasLiveToken = false;
                Changed(nameof(HasLiveToken));
                Status = "Stopped";
                ConnectionChanged();
                return;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("The server accepted the stop request but is still responding. Wait for its current operation to finish.");
    }

    private void PersistSettings(ServerOptions value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        string temporary = settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            JsonObject root = File.Exists(settingsPath) ? JsonNode.Parse(File.ReadAllText(settingsPath))?.AsObject() ?? new JsonObject() : new JsonObject();
            var signing = root["Signing"] as JsonObject ?? new JsonObject();
            foreach (var field in JsonSerializer.SerializeToNode(value, JsonOptions)!.AsObject())
                signing[field.Key] = field.Value?.DeepClone();
            root["Signing"] = signing;
            File.WriteAllText(temporary, root.ToJsonString(JsonOptions));
            File.Move(temporary, settingsPath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task<CertificateDiscoveryResult> RunCertificateDiscoveryAsync()
    {
        var start = CreateServerStartInfo();
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.ArgumentList.Add("--quiet");
        start.ArgumentList.Add("--list-certificates");
        start.ArgumentList.Add("--settings");
        start.ArgumentList.Add(settingsPath);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Certificate discovery could not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException)
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            throw new TimeoutException("Provider discovery exceeded 30 seconds. Check middleware and process architecture.");
        }
        await error;
        if (process.ExitCode != 0) throw new InvalidOperationException($"Provider discovery exited with code {process.ExitCode}. Check saved module paths and TLS configuration.");
        return JsonSerializer.Deserialize<CertificateDiscoveryResult>(await output, JsonOptions)
            ?? throw new InvalidOperationException("Certificate discovery returned no result.");
    }

    private ProcessStartInfo CreateServerStartInfo()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "server", "BetterMoldSign.Server.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("The signing server is missing. Build the full solution or reinstall the desktop app.", executable);
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true };
        start.Environment["Signing__NativeApiKey"] = savedSettings.NativeApiKey!;
        return start;
    }

    private async Task<HttpResponseMessage?> SendAsync(ServerOptions connection, HttpMethod method, string path, TimeSpan timeout)
    {
        using var request = new HttpRequestMessage(method, new Uri(ServerBaseAddress(connection), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.NativeApiKey!);
        using var cancellation = new CancellationTokenSource(timeout);
        try { return await httpClient.SendAsync(request, cancellation.Token); }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
    }

    private async Task<bool> HasManagementAsync(ServerOptions connection)
    {
        using var response = await SendAsync(connection, HttpMethod.Get, "/v1/host/status", TimeSpan.FromSeconds(1));
        return response?.IsSuccessStatusCode == true;
    }

    private async Task<bool> HasHelloAsync(ServerOptions connection)
    {
        using var response = await SendAsync(connection, HttpMethod.Get, "/hello", TimeSpan.FromSeconds(1));
        return response?.IsSuccessStatusCode == true;
    }

    private static Uri ServerBaseAddress(ServerOptions connection) => connection.HttpPort > 0
        ? new Uri($"http://127.0.0.1:{connection.HttpPort}/")
        : new Uri($"https://localhost.cts.md:{connection.HttpsPort}/");

    private static ServerOptions Copy(ServerOptions value) => JsonSerializer.Deserialize<ServerOptions>(JsonSerializer.Serialize(value, JsonOptions), JsonOptions)!;

    private static ServerOptions LoadSettings(string path)
    {
        if (!File.Exists(path)) return new ServerOptions();
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        if (!json.RootElement.TryGetProperty("Signing", out JsonElement signing)) return new ServerOptions();
        return signing.Deserialize<ServerOptions>(JsonOptions) ?? new ServerOptions();
    }

    private void RefreshCommands()
    {
        foreach (ICommand command in new[] { StartCommand, StopCommand, RefreshCommand, SaveCommand, PreparePortalSetupCommand })
            ((AsyncUiCommand)command).Refresh();
    }

    private void ConnectionChanged()
    {
        Changed(nameof(HttpEndpoint)); Changed(nameof(HttpsEndpoint)); Changed(nameof(BrowserReadiness));
    }

    private void RefreshStampPreview()
    {
        Changed(nameof(StampLeft)); Changed(nameof(StampTop)); Changed(nameof(StampWidth)); Changed(nameof(StampHeight)); Changed(nameof(AppearanceText));
    }

    private static double Clamp(double value, double minimum, double maximum) => Math.Clamp(double.IsFinite(value) ? value : minimum, minimum, Math.Max(minimum, maximum));
    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await operationGate.WaitAsync();
        try { serverProcess?.Dispose(); serverProcess = null; }
        finally { operationGate.Release(); }
    }
}

public sealed record CertificateRow(string Name, string Provider, string KeyStatus, string Trust, string Device);
