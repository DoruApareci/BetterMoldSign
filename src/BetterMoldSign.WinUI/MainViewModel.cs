using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using BetterMoldSign.Core;
using BetterMoldSign.Desktop;
using Microsoft.UI.Xaml.Data;

namespace BetterMoldSign.WinUI;

[Bindable]
public sealed partial class MainViewModel : ObservableModel, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ProfileDatabase profile;
    private readonly string databasePath;
    private readonly HttpClient client;
    private readonly SemaphoreSlim gate = new(1, 1);
    private ServerOptions applied;
    private Process? process;
    private bool running;
    private bool busy;
    private bool? requestedServerState;
    private string status = "Server stopped";
    private string error = "";
    private string theme;
    private string language;
    private string modules;
    private byte[]? selectedDocument;
    private string selectedPath = "";
    private readonly List<(string Template, object?[] Arguments)> verificationLines = [("Open a PDF to inspect its signatures.", [])];
    private CertificateItem? selectedCertificate;
    private AppearanceProfileItem? selectedAppearanceProfile;
    private string appearanceProfileName = "";
    private byte[]? signedDocument;
    private bool signedDocumentSaved;

    public MainViewModel() : this(null, null) { }

    internal MainViewModel(string? isolatedDatabasePath, HttpMessageHandler? handler)
    {
        client = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
        string[] args = Environment.GetCommandLineArgs();
        int index = Array.FindIndex(args, value => value.Equals("--database", StringComparison.OrdinalIgnoreCase));
        databasePath = isolatedDatabasePath ?? (index >= 0 ? index + 1 < args.Length ? args[index + 1] : throw new ArgumentException("An absolute database path is required.") : ProfileDatabase.DefaultPath);
        bool newProfile = !File.Exists(databasePath);
        profile = new ProfileDatabase(databasePath);
        if (index < 0 && isolatedDatabasePath is null) profile.ImportLegacySettings(Path.Combine(Path.GetDirectoryName(databasePath)!, "settings.json"));
        profile.EnsureBuiltInSignatureProfiles(newProfile && !File.Exists(Path.Combine(Path.GetDirectoryName(databasePath)!, "settings.json")));
        applied = profile.LoadSettings();
        language = applied.ApplicationLanguage;
        AppText.SetLanguage(language);
        LoadTraySettings();
        if (string.IsNullOrWhiteSpace(applied.NativeApiKey) || applied.HttpsPort != 0 && string.IsNullOrWhiteSpace(applied.TlsCertificatePath))
        {
            if (string.IsNullOrWhiteSpace(applied.NativeApiKey)) applied.NativeApiKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            if (applied.HttpsPort != 0 && string.IsNullOrWhiteSpace(applied.TlsCertificatePath))
            {
                int http = applied.HttpPort, https = applied.HttpsPort;
                PortalSetup.Prepare(applied, databasePath);
                applied.HttpPort = http; applied.HttpsPort = https;
            }
            profile.SaveSettings(applied);
        }
        ServerDraft = Copy(applied);
        Appearance = applied.PdfSignatureAppearance.Copy();
        modules = string.Join(Environment.NewLine, applied.Pkcs11Modules);
        theme = applied.ApplicationTheme;
        ReloadAppearanceProfiles();
        Documents.CollectionChanged += (_, _) =>
        {
            for (int index = 0; index < Documents.Count; index++) Documents[index].Position = index + 1;
        };
    }

    public ServerOptions ServerDraft { get; }
    public PdfSignatureAppearanceOptions Appearance { get; private set; }
    public ObservableCollection<CertificateItem> Certificates { get; } = [];
    public ObservableCollection<CertificateItem> SigningCertificates { get; } = [];
    public ObservableCollection<AppearanceProfileItem> AppearanceProfiles { get; } = [];
    public AppearanceProfileItem? SelectedAppearanceProfile
    {
        get => selectedAppearanceProfile;
        set
        {
            if (selectedAppearanceProfile == value) return;
            selectedAppearanceProfile = value;
            if (value is not null) { Appearance = value.Appearance.Copy(); AppearanceProfileName = value.Name; }
            Changed(); Changed(nameof(Appearance)); Changed(nameof(StampText)); Changed(nameof(CanSetDefaultProfile));
            foreach (string property in AppearanceProperties) Changed(property);
        }
    }
    private static readonly string[] AppearanceProperties = [nameof(StampEnabled), nameof(ShowSignerName), nameof(ShowDate), nameof(ShowIssuer), nameof(CustomText), nameof(LogoPath), nameof(ImagePosition), nameof(SignatureFontFamily), nameof(ShowStampBorder), nameof(ReasonText), nameof(LocationText), nameof(FooterText), nameof(FooterBox), nameof(TextColor), nameof(BackgroundColor), nameof(BorderColor), nameof(FontSize), nameof(LeftPercent), nameof(TopPercent), nameof(WidthPercent), nameof(HeightPercent), nameof(DefaultPage), nameof(WidthMillimetres), nameof(HeightMillimetres), nameof(TextFields), nameof(HasSignatureImage), nameof(SignatureImageName)];
    public string AppearanceProfileName { get => appearanceProfileName; set { appearanceProfileName = value; Changed(); } }
    public bool StartServerOnAppLaunch { get => ServerDraft.StartServerOnAppLaunch; set { ServerDraft.StartServerOnAppLaunch = value; Changed(); } }
    public bool HasSignedDocument => signedDocument is not null;
    public bool HasUnsavedSignedDocument => HasSignedDocument && !signedDocumentSaved;
    public bool IsBusy { get => busy; private set { busy = value; Changed(); Changed(nameof(CanAct)); Changed(nameof(CanSetDefaultProfile)); } }
    public bool CanAct => !IsBusy;
    public bool IsServerEnabled => requestedServerState ?? running;
    public bool IsRunning => running;
    public bool HasLiveToken { get; private set; }
    public bool HasPresentCard { get; private set; }
    public string Status { get => AppText.Text(status); private set { status = value; Changed(); } }
    public string Error { get => AppText.Text(error); private set { error = value; Changed(); } }
    private readonly List<(string Template, object?[] Arguments)> providerStatusLines = [("Refresh to discover installed certificates.", [])];
    private readonly List<string> providerStatusExtra = [];
    public string ProviderStatus => string.Join(Environment.NewLine,
        providerStatusLines.Select(line => line.Arguments.Length == 0 ? AppText.Text(line.Template) : AppText.Format(line.Template, line.Arguments))
            .Concat(providerStatusExtra));
    public string DatabasePath => databasePath;
    public Task<IReadOnlyList<UsageHistoryEntry>> ReadHistoryAsync(DateTimeOffset? start, DateTimeOffset? end, UsageHistoryEntry? before = null) =>
        Task.Run(() => profile.GetUsageHistory(start, end, before, 101));
    public string Endpoint => applied.HttpPort != 0 ? $"http://127.0.0.1:{applied.HttpPort}" : $"https://localhost.cts.md:{applied.HttpsPort}";
    public string ThemePreference
    {
        get => theme;
        set
        {
            if (value is not ("System" or "Light" or "Dark") || value == theme) return;
            try { profile.SaveApplicationTheme(value); theme = value; }
            catch (Exception failure) { Error = AppText.Text("The theme could not be saved: ") + failure.Message; }
            Changed();
        }
    }
    public string LanguagePreference
    {
        get => language;
        set
        {
            if (value is not ("en" or "ro" or "ru") || value == language) return;
            try
            {
                profile.SaveApplicationLanguage(value);
                language = value;
                AppText.SetLanguage(value);
                Changed(); Changed(nameof(Status)); Changed(nameof(Error)); Changed(nameof(DocumentProgress));
            }
            catch (Exception failure) { Error = AppText.Format("The language could not be saved: {0}", failure.Message); }
        }
    }
    public double HttpPort { get => ServerDraft.HttpPort; set { if (double.IsFinite(value)) ServerDraft.HttpPort = checked((int)value); Changed(); } }
    public string PreviewInformationLayout
    {
        get => ServerDraft.PreviewInformationLayout;
        set
        {
            if (value is not ("Top" or "Side") || value == PreviewInformationLayout) return;
            try { profile.SavePreviewInformationLayout(value); ServerDraft.PreviewInformationLayout = value; Changed(); }
            catch (Exception failure) { Error = AppText.Format("The preview layout could not be saved: {0}", failure.Message); }
        }
    }
    public double HttpsPort { get => ServerDraft.HttpsPort; set { if (double.IsFinite(value)) ServerDraft.HttpsPort = checked((int)value); Changed(); } }
    public string TlsCertificatePath { get => ServerDraft.TlsCertificatePath ?? ""; set { ServerDraft.TlsCertificatePath = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Changed(); } }
    public string TimestampUrl { get => ServerDraft.TimestampUrl ?? ""; set { ServerDraft.TimestampUrl = value; Changed(); } }
    public string Pkcs11Modules { get => modules; set { modules = value; Changed(); } }
    public string AllowedOriginsText { get => string.Join(Environment.NewLine, ServerDraft.AllowedOrigins); set { ServerDraft.AllowedOrigins = value.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); Changed(); } }
    public bool StampEnabled { get => Appearance.Enabled; set { Appearance.Enabled = value; AppearanceChanged(); } }
    public bool ShowSignerName { get => Appearance.ShowSignerName; set { Appearance.ShowSignerName = value; AppearanceChanged(); } }
    public bool ShowDate { get => Appearance.ShowSignedDate; set { Appearance.ShowSignedDate = value; AppearanceChanged(); } }
    public bool ShowIssuer { get => Appearance.ShowIssuer; set { Appearance.ShowIssuer = value; AppearanceChanged(); } }
    public string CustomText { get => Appearance.CustomText; set { Appearance.CustomText = value; AppearanceChanged(); } }
    public string LogoPath { get => Appearance.LogoImagePath ?? ""; set { Appearance.LogoImagePath = string.IsNullOrWhiteSpace(value) ? null : value; Changed(nameof(SignatureImageName)); Changed(nameof(HasSignatureImage)); AppearanceChanged(); } }
    public string ImagePosition { get => Appearance.LogoPosition; set { Appearance.LogoPosition = value; AppearanceChanged(); } }
    public string SignatureFontFamily { get => Appearance.FontFamily; set { if (!string.IsNullOrWhiteSpace(value)) Appearance.FontFamily = value; AppearanceChanged(); } }
    public bool ShowStampBorder { get => Appearance.ShowBorder; set { Appearance.ShowBorder = value; AppearanceChanged(); } }
    public string ReasonText { get => Appearance.Reason; set { Appearance.Reason = value; AppearanceChanged(); } }
    public string LocationText { get => Appearance.Location; set { Appearance.Location = value; AppearanceChanged(); } }
    public string FooterText { get => Appearance.FooterText; set { Appearance.FooterText = value; AppearanceChanged(); } }
    public bool FooterBox { get => Appearance.FooterBox; set { Appearance.FooterBox = value; AppearanceChanged(); } }
    public string TextColor { get => Appearance.TextColor; set { Appearance.TextColor = value; AppearanceChanged(); } }
    public string BackgroundColor { get => Appearance.BackgroundColor; set { Appearance.BackgroundColor = value; AppearanceChanged(); } }
    public string BorderColor { get => Appearance.BorderColor; set { Appearance.BorderColor = value; AppearanceChanged(); } }
    public double FontSize { get => Appearance.FontSize; set { if (double.IsFinite(value)) Appearance.FontSize = Math.Clamp(value, 5, 22); AppearanceChanged(); } }
    public double LeftPercent { get => Appearance.X * 100; set { if (double.IsFinite(value)) Appearance.X = Math.Clamp(value / 100, 0, 1 - StampSize.Width); AppearanceChanged(); } }
    public double TopPercent { get => Appearance.Y * 100; set { if (double.IsFinite(value)) Appearance.Y = Math.Clamp(value / 100, 0, 1 - StampSize.Height); AppearanceChanged(); } }
    public double WidthPercent { get => Appearance.Width * 100; set { if (double.IsFinite(value)) { Appearance.WidthMillimetres = Appearance.HeightMillimetres = null; Appearance.Width = Math.Clamp(value / 100, 0.02, Math.Max(0.02, 1 - Appearance.X)); } AppearanceChanged(); } }
    public double HeightPercent { get => Appearance.Height * 100; set { if (double.IsFinite(value)) { Appearance.WidthMillimetres = Appearance.HeightMillimetres = null; Appearance.Height = Math.Clamp(value / 100, 0.02, Math.Max(0.02, 1 - Appearance.Y)); } AppearanceChanged(); } }
    public double DefaultPage { get => Appearance.PageNumber; set { if (double.IsFinite(value) && (value == -1 || value >= 1)) Appearance.PageNumber = checked((int)value); AppearanceChanged(); } }
    public string DocumentName => selectedDocument is null ? AppText.Text("Built-in Lorem Ipsum preview") : Path.GetFileName(selectedPath);
    public string Verification => string.Join(Environment.NewLine,
        verificationLines.Select(line => line.Arguments.Length == 0 ? AppText.Text(line.Template) : AppText.Format(line.Template, line.Arguments)));
    private void SetVerification(params (string Template, object?[] Arguments)[] lines)
    {
        verificationLines.Clear();
        verificationLines.AddRange(lines);
        Changed(nameof(Verification));
    }
    public string StampText => Appearance.FormatText(SelectedCertificate?.SubjectName ?? AppText.Text("Sample signer"),
        SelectedCertificate?.IssuerName ?? AppText.Text("Sample certificate authority"), DateTimeOffset.Now);
    public CertificateItem? SelectedCertificate { get => selectedCertificate; set { selectedCertificate = value; Changed(); Changed(nameof(StampText)); } }
    public bool HasSelectedDocument => selectedDocument is not null;
    public string SelectedDocumentPath => selectedPath;
    public string TrustNotice
    {
        get
        {
            try { return PortalSetup.Inspect(applied).Trusted ? AppText.Text("Local HTTPS certificate is trusted in this Windows account.") : AppText.Text("Windows trust is required for MSign. Review the localhost certificate below."); }
            catch (Exception error) { return error.Message; }
        }
    }
    public string PortalFingerprint { get { try { return PortalSetup.Inspect(applied).Sha256; } catch { return ""; } } }
    public bool NeedsPortalTrust { get { try { return !PortalSetup.Inspect(applied).Trusted; } catch { return false; } } }
    public PortalCertificateInfo InspectPortalCertificate() => PortalSetup.Inspect(applied);

    public Task InitializeAsync() => RunAsync(async () =>
    {
        if (applied.StartServerOnAppLaunch || Environment.GetCommandLineArgs().Contains("--resume-server", StringComparer.Ordinal)) await StartCoreAsync();
        await RefreshCoreAsync(false);
    });

    public async Task RefreshAsync(bool liveOnly = false)
    {
        if (!liveOnly) { await RunAsync(() => RefreshCoreAsync(false)); return; }
        if (IsBusy || !await gate.WaitAsync(0)) return;
        try { await RefreshCoreAsync(true); }
        catch (Exception failure) { Error = failure.Message; HasLiveToken = false; Changed(nameof(HasLiveToken)); }
        finally { gate.Release(); }
    }

    private async Task RefreshCoreAsync(bool liveOnly)
    {
        bool active = await IsActiveAsync();
        SetRunning(active);
        if (!active && liveOnly) return;
        CertificateDiscoveryResult discovery;
        if (active)
        {
            string path = liveOnly ? "/v1/host/certificates?passive=true" : "/v1/host/certificates";
            using var response = await SendAsync(HttpMethod.Get, path, TimeSpan.FromSeconds(30));
            await RequireSuccess(response);
            discovery = JsonSerializer.Deserialize<CertificateDiscoveryResult>(await response!.Content.ReadAsStringAsync(), Json)!;
        }
        else discovery = await DiscoverOfflineAsync();
        HasLiveToken = active && discovery.Certificates.Any(value => WindowsCertificates.IsDirectTokenProvider(value.ProviderId));
        providerStatusLines.Clear();
        providerStatusExtra.Clear();
        providerStatusLines.Add(("{0} • {1} middleware modules • {2} public certificates",
            [discovery.ProcessArchitecture, discovery.ConfiguredPkcs11Modules, discovery.Certificates.Count]));
        providerStatusExtra.AddRange(discovery.DiscoveryErrors);
        HasPresentCard = false;
        if (active)
        {
            using var cardsResponse = await SendAsync(HttpMethod.Get, "/v1/host/cards", TimeSpan.FromSeconds(5));
            if (cardsResponse?.IsSuccessStatusCode == true)
            {
                var cards = JsonSerializer.Deserialize<SmartCardDiscoveryResult>(await cardsResponse.Content.ReadAsStringAsync(), Json)!;
                HasPresentCard = cards.Readers.Any(reader => reader.Present);
                providerStatusLines.Add(("{0} smart-card readers; {1} cards present. Presence does not establish signing support.",
                    [cards.Readers.Count, cards.Readers.Count(reader => reader.Present)]));
                providerStatusExtra.AddRange(cards.Errors);
            }
        }
        Changed(nameof(HasPresentCard));
        Changed(nameof(HasLiveToken)); Changed(nameof(ProviderStatus));
        if (liveOnly) return;
        var preferences = profile.GetCertificatePreferences().ToDictionary(value => value.Sha256, StringComparer.OrdinalIgnoreCase);
        string? selectedId = SelectedCertificate?.Certificate.ProviderId + ":" + SelectedCertificate?.Sha256;
        Certificates.Clear(); SigningCertificates.Clear();
        foreach (CertificateModel certificate in discovery.Certificates)
        {
            if (certificate.CertificateBase64 is null) continue;
            string sha256 = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(certificate.CertificateBase64)));
            preferences.TryGetValue(sha256, out var preference);
            var item = new CertificateItem(certificate, sha256, preference?.Visible ?? true, preference?.Enabled ?? true);
            Certificates.Add(item);
            if (item.Visible && item.Enabled && item.CanSign) SigningCertificates.Add(item);
        }
        SelectedCertificate = SigningCertificates.FirstOrDefault(item => item.Certificate.ProviderId + ":" + item.Sha256 == selectedId) ?? SigningCertificates.FirstOrDefault();
    }

    public Task SetServerEnabledAsync(bool value) => RunAsync(async () =>
    {
        requestedServerState = value; Changed(nameof(IsServerEnabled));
        try { if (value) await StartCoreAsync(); else await StopCoreAsync(); }
        finally { requestedServerState = null; Changed(nameof(IsServerEnabled)); }
    });

    public Task SaveServerAsync() => RunAsync(async () =>
    {
        ServerOptions next = Copy(ServerDraft);
        next.Pkcs11Modules = modules.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        next.Validate();
        bool restart = running;
        if (restart) await StopCoreAsync();
        profile.SaveServerSettings(next);
        applied = profile.LoadSettings();
        Changed(nameof(Endpoint)); Changed(nameof(TrustNotice)); Changed(nameof(PortalFingerprint));
        if (restart) await StartCoreAsync();
        Status = restart ? "Server settings saved; server running" : "Server settings saved";
    });

    public Task SaveThemeAsync() => RunAsync(() =>
    {
        profile.SaveApplicationTheme(ThemePreference); Status = "App theme saved";
        return Task.CompletedTask;
    });

    public Task SaveSignatureAsync() => RunAsync(() =>
    {
        Appearance.Validate();
        string id = profile.SaveSignatureProfile(SelectedAppearanceProfile?.Id, AppearanceProfileName, Appearance);
        ReloadAppearanceProfiles(id);
        Status = "Signature profile saved.";
        return Task.CompletedTask;
    });

    public bool CanSetDefaultProfile => CanAct && SelectedAppearanceProfile is { IsActive: false };
    public Task SetDefaultSignatureProfileAsync() => RunAsync(() =>
    {
        string id = SelectedAppearanceProfile?.Id ?? throw new InvalidOperationException("Save the profile before making it the default.");
        profile.SetActiveSignatureProfile(id);
        ReloadAppearanceProfiles(id);
        Status = "Default signature profile updated.";
        Changed(nameof(CanSetDefaultProfile));
        return Task.CompletedTask;
    });

    public void NewSignatureProfile()
    {
        SelectedAppearanceProfile = null;
        AppearanceProfileName = "New signature profile";
    }

    public Task DeleteSignatureProfileAsync() => RunAsync(() =>
    {
        if (SelectedAppearanceProfile is null) return Task.CompletedTask;
        profile.DeleteSignatureProfile(SelectedAppearanceProfile.Id);
        ReloadAppearanceProfiles();
        Status = "Signature profile deleted";
        return Task.CompletedTask;
    });

    private void ReloadAppearanceProfiles(string? selectedId = null)
    {
        AppearanceProfiles.Clear();
        foreach (var item in profile.GetSignatureProfiles()) AppearanceProfiles.Add(new AppearanceProfileItem(item));
        selectedAppearanceProfile = null;
        SelectedAppearanceProfile = AppearanceProfiles.FirstOrDefault(item => item.Id == selectedId)
            ?? AppearanceProfiles.FirstOrDefault(item => item.IsActive) ?? AppearanceProfiles.FirstOrDefault();
    }

    public Task SaveCertificatesAsync() => RunAsync(() =>
    {
        var groups = Certificates.GroupBy(item => item.Sha256, StringComparer.OrdinalIgnoreCase).ToArray();
        profile.SetCertificatePreferences(groups.Select(group => new CertificatePreference(group.Key, group.First().UseForSigning, group.First().UseForSigning)));
        foreach (var group in groups)
        {
            CertificateItem preference = group.First();
            foreach (var item in group) item.UseForSigning = preference.UseForSigning;
        }
        CertificateItem? selected = SelectedCertificate;
        SigningCertificates.Clear();
        foreach (var item in Certificates.Where(value => value.Visible && value.Enabled && value.CanSign)) SigningCertificates.Add(item);
        SelectedCertificate = selected is not null && SigningCertificates.Contains(selected) ? selected : null;
        Status = "Signing certificate preferences saved";
        return Task.CompletedTask;
    });

    public Task LoadDocumentAsync(string path) => RunAsync(() => LoadDocumentCoreAsync(path));
    private async Task LoadDocumentCoreAsync(string path)
    {
        if (HasUnsavedSignedDocument) throw new InvalidOperationException("Save or discard the pending signed result before loading another file.");
        byte[] data = await ReadPdfAsync(path);
        selectedDocument = data; selectedPath = Path.GetFullPath(path); signedDocument = null;
        SetVerification(("Ready to verify signatures or sign this PDF.", []));
        Changed(nameof(DocumentName)); Changed(nameof(HasSelectedDocument));
        Changed(nameof(HasSignedDocument));
    }

    public Task VerifyAsync() => RunAsync(async () =>
    {
        byte[] data = selectedDocument ?? throw new InvalidOperationException("Open a PDF first.");
        var report = await Task.Run(() => DocumentVerification.VerifyPdf(data));
        SetVerification(
            report.Signatures.Count == 0
                ? [("No embedded PDF signatures found.", [])]
                : [
                    (report.IsValid ? "Integrity verified." : "Integrity verification failed.", []),
                    .. report.Signatures.Select(signature => ("{0} • {1} • integrity {2}",
                        (object?[])[signature.SignerName, signature.Format, AppText.Text(signature.IntegrityValid ? "valid" : "invalid")])),
                    ("Certificate trust, qualification and revocation were not evaluated.", []),
                    .. report.Errors.Select(error => (error, (object?[])[])),
                ]);
    });

    public Task SignAsync() => RunAsync(() => SignDocumentCoreAsync());
    private async Task SignDocumentCoreAsync(bool selectCertificateInReview = false)
    {
        if (HasUnsavedSignedDocument) throw new InvalidOperationException("Save or discard the pending signed result first.");
        signedDocument = null; signedDocumentSaved = false; Changed(nameof(HasSignedDocument));
        byte[] data = selectedDocument ?? throw new InvalidOperationException("Open a PDF first.");
        CertificateItem? certificate = selectCertificateInReview ? null : SelectedCertificate ?? throw new InvalidOperationException("Select an enabled signing certificate.");
        if (!running) throw new InvalidOperationException("Enable the local server first.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseAddress(), "/sign/data"))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { algorithm = "SHA-256", certificate = certificate?.Certificate, selectCertificateInReview, signatureType = "Embedded", contentType = "Binary", signFormat = "PAdES-T", pdfAppearance = selectCertificateInReview ? null : Appearance.Copy(), data = Convert.ToBase64String(data) }, Json), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", applied.NativeApiKey);
        using var posted = await client.SendAsync(request);
        await RequireSuccess(posted);
        Uri location = posted.Headers.Location is { } relative ? new Uri(BaseAddress(), relative) : throw new InvalidOperationException("The server did not return a signing session.");
        if (location.Scheme != BaseAddress().Scheme || location.Host != BaseAddress().Host || location.Port != BaseAddress().Port || !location.AbsolutePath.StartsWith("/sign/data/PKCS11/", StringComparison.Ordinal))
            throw new InvalidOperationException("The server returned an unexpected result location.");
        Status = "Approve this PDF locally and enter the token PIN when asked.";
        using var result = await SendAsync(HttpMethod.Get, location.PathAndQuery, TimeSpan.FromMinutes(6));
        await RequireSuccess(result);
        using var json = JsonDocument.Parse(await result!.Content.ReadAsStringAsync());
        signedDocument = Convert.FromBase64String(json.RootElement.GetProperty("base64File").GetString()!);
        Changed(nameof(HasSignedDocument));
        Status = "Signature completed. Choose where to save the signed PDF.";
    }

    public Task SaveSignedDocumentAsync(string targetPath) => RunAsync(() => SaveSignedDocumentCoreAsync(targetPath));
    private async Task SaveSignedDocumentCoreAsync(string targetPath)
    {
        byte[] data = signedDocument ?? throw new InvalidOperationException("Sign the document first.");
        targetPath = Path.GetFullPath(targetPath);
        if (string.Equals(targetPath, Path.GetFullPath(selectedPath), StringComparison.OrdinalIgnoreCase)
            || Documents.Any(item => string.Equals(item.OriginalPath, targetPath, StringComparison.OrdinalIgnoreCase)
                || item != pendingDocument && string.Equals(item.OutputPath, targetPath, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose a new filename to preserve original PDFs and earlier signed results.");
        string temporary = Path.Combine(Path.GetDirectoryName(targetPath)!, ".bettermoldsign-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await file.WriteAsync(data); await file.FlushAsync();
            }
            File.Move(temporary, targetPath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        signedDocumentSaved = true;
        Status = AppText.Format("Signed PDF saved: {0}", Path.GetFileName(targetPath));
    }

    public Task DeleteCertificateAsync(CertificateItem certificate) => AdministerCertificateAsync("/v1/host/certificates/delete", certificate, "Certificate removed from Windows personal certificates.");
    public Task ChangeTokenPinAsync(CertificateItem certificate) => AdministerCertificateAsync("/v1/host/token/change-pin", certificate, "Token PIN changed.");
    public Task ChangeTokenPinWithMiddlewareAsync(CertificateItem certificate) =>
        AdministerCertificateAsync("/v1/host/token/change-pin-middleware", certificate, "Token PIN changed.");
    private Task AdministerCertificateAsync(string path, CertificateItem certificate, string success) => RunAsync(async () =>
    {
        if (!running) throw new InvalidOperationException("Enable the local server first.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseAddress(), path))
        {
            Content = new StringContent(JsonSerializer.Serialize(certificate.Certificate, Json), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", applied.NativeApiKey);
        using var response = await client.SendAsync(request);
        await RequireSuccess(response);
        string? cleanupWarning = null;
        if (path == "/v1/host/certificates/delete")
        {
            try { profile.RemoveCertificatePreference(certificate.Sha256); }
            catch (Exception failure) when (failure is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            {
                cleanupWarning = "The certificate was removed from Windows, but its saved preference could not be removed. Check database access and refresh the certificate list.";
            }
        }
        Status = success;
        await RefreshCoreAsync(false);
        Status = success;
        if (cleanupWarning is not null) Error = cleanupWarning;
    });

    public byte[] PreviewBytes() => selectedDocument ?? DocumentTemplate.CreateLoremPdf();
    public void MoveStamp(double dx, double dy) { Appearance.X = Math.Clamp(Appearance.X + dx, 0, 1 - StampSize.Width); Appearance.Y = Math.Clamp(Appearance.Y + dy, 0, 1 - StampSize.Height); Changed(nameof(LeftPercent)); Changed(nameof(TopPercent)); AppearanceChanged(); }
    public void TrustReviewedCertificate(string fingerprint) { PortalSetup.Trust(applied, fingerprint); Changed(nameof(TrustNotice)); }

    private void AppearanceChanged([CallerMemberName] string? property = null) { Changed(property); Changed(nameof(StampText)); Changed(nameof(Appearance)); }
    private async Task RunAsync(Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true; Error = "";
        await gate.WaitAsync();
        try { await action(); }
        catch (Exception failure) { Error = failure.Message; HasLiveToken = false; Changed(nameof(HasLiveToken)); }
        finally { IsBusy = false; gate.Release(); }
    }

    private async Task StartCoreAsync()
    {
        if (await IsActiveAsync()) { SetRunning(true); return; }
        using (var hello = await SendAsync(HttpMethod.Get, "/hello", TimeSpan.FromSeconds(1)))
            if (hello?.IsSuccessStatusCode == true) throw new InvalidOperationException("Another MoldSign server uses the configured port. Stop it explicitly before enabling this server.");
        applied = profile.LoadSettings(); applied.Validate();
        process?.Dispose();
        var start = ServerStartInfo(); start.ArgumentList.Add("--quiet");
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the separate signing server.");
        for (int attempt = 0; attempt < 40; attempt++)
        {
            if (process.HasExited) throw new InvalidOperationException(AppText.Format("The signing server exited with code {0}. Check saved ports and TLS settings.", process.ExitCode));
            if (await IsActiveAsync()) { SetRunning(true); return; }
            await Task.Delay(250);
        }
        throw new TimeoutException("Server startup did not become reachable. Check the localhost certificate and ports.");
    }

    private async Task StopCoreAsync()
    {
        if (!running && !await IsActiveAsync()) { SetRunning(false); return; }
        using var response = await SendAsync(HttpMethod.Post, "/v1/host/stop", TimeSpan.FromSeconds(5));
        await RequireSuccess(response);
        for (int attempt = 0; attempt < 30; attempt++)
        {
            if (!await IsActiveAsync()) { SetRunning(false); return; }
            await Task.Delay(100);
        }
        throw new TimeoutException("Server shutdown is still pending. Complete any local approval first.");
    }

    private void SetRunning(bool value) { if (running == value) return; running = value; if (!value) { HasLiveToken = false; HasPresentCard = false; } Changed(nameof(IsRunning)); Changed(nameof(IsServerEnabled)); Changed(nameof(HasLiveToken)); Changed(nameof(HasPresentCard)); Status = value ? "Server running" : "Server stopped"; }
    private ProcessStartInfo ServerStartInfo()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "server", "BetterMoldSign.Server.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("The separate signing server was not found. Build or publish both apps.");
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--database"); start.ArgumentList.Add(databasePath); return start;
    }
    private async Task<CertificateDiscoveryResult> DiscoverOfflineAsync()
    {
        var start = ServerStartInfo(); start.ArgumentList.Add("--quiet"); start.ArgumentList.Add("--list-all-certificates"); start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Discovery could not start.");
        Task<string> output = child.StandardOutput.ReadToEndAsync(); Task<string> errors = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { if (!child.HasExited) child.Kill(); throw; }
        await errors;
        if (child.ExitCode != 0) throw new InvalidOperationException("Provider discovery failed. Check installed middleware and process architecture.");
        return JsonSerializer.Deserialize<CertificateDiscoveryResult>(await output, Json) ?? throw new InvalidOperationException("Discovery returned no result.");
    }
    private async Task<bool> IsActiveAsync() { using var response = await SendAsync(HttpMethod.Get, "/v1/host/status", TimeSpan.FromSeconds(1)); return response?.IsSuccessStatusCode == true; }
    private Uri BaseAddress() => new(Endpoint + "/");
    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, TimeSpan timeout)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseAddress(), path)); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", applied.NativeApiKey);
        using var cancel = new CancellationTokenSource(timeout);
        try { return await client.SendAsync(request, cancel.Token); }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
    }
    private static async Task RequireSuccess(HttpResponseMessage? response)
    {
        if (response is null) throw new InvalidOperationException("The local server is unreachable.");
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) throw new InvalidOperationException("Complete or cancel the pending signing approval before changing server state.");
        string detail = response.Headers.TryGetValues("error", out var messages) ? messages.First() : response.ReasonPhrase ?? "Operation failed";
        await Task.CompletedTask;
        throw new InvalidOperationException(detail);
    }
    private static ServerOptions Copy(ServerOptions value) => JsonSerializer.Deserialize<ServerOptions>(JsonSerializer.Serialize(value, Json), Json)!;
    public void Dispose() { process?.Dispose(); client.Dispose(); }
}

[Bindable]
public sealed class CertificateItem(CertificateModel certificate, string sha256, bool visible, bool enabled) : ObservableModel
{
    public CertificateModel Certificate { get; } = certificate;
    public string Sha256 { get; } = sha256;
    public string Sha1 { get; } = Convert.ToHexString(SHA1.HashData(Convert.FromBase64String(certificate.CertificateBase64!)));
    public string DisplayName => Certificate.CertificateName ?? Certificate.Label ?? AppText.Text("Certificate");
    public string SubjectName { get; } = Name(certificate, issuer: false);
    public string IssuerName { get; } = Name(certificate, issuer: true);
    public bool CanSign { get; } = SigningCandidate(certificate);
    private static bool SigningCandidate(CertificateModel model)
    {
        bool directToken = WindowsCertificates.IsDirectTokenProvider(model.ProviderId);
        if (!model.PrivateKeyPresent && !directToken) return false;
        using var value = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(Convert.FromBase64String(model.CertificateBase64!));
        try
        {
            WindowsCertificates.EnsureSigningUsage(value);
            using var rsa = value.GetRSAPublicKey();
            using var ec = value.GetECDsaPublicKey();
            return rsa is not null || (!directToken && ec is not null);
        }
        catch (CryptographicException) { return false; }
    }
    private static string Name(CertificateModel model, bool issuer)
    {
        using var value = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(Convert.FromBase64String(model.CertificateBase64!));
        return value.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, issuer);
    }
    public string Provider => WindowsCertificates.IsDirectTokenProvider(Certificate.ProviderId) ? AppText.Text("USB token / card") : AppText.Text("Windows CSP / CNG");
    public string HeaderProvider => WindowsCertificates.IsDirectTokenProvider(Certificate.ProviderId) ? AppText.Text("USB token") : AppText.Text("Windows");
    public string HeaderName
    {
        get
        {
            string name = SubjectName;
            int slash = name.LastIndexOf('/');
            return name.Length > 80 && slash >= 0 && name[(slash + 1)..].Contains('@') ? name[(slash + 1)..] : name;
        }
    }
    public string HeaderIssuer => string.Equals(SubjectName, IssuerName, StringComparison.OrdinalIgnoreCase) ? "" : IssuerName;
    public string KeyStatus => Certificate.KeyAvailability is null ? AppText.Text("unconfirmed") : AppText.Text(Certificate.KeyAvailability);
    public string TrustStatus => Certificate.Verified < 0 ? AppText.Text("Not evaluated") : Certificate.Verified == 0 ? AppText.Text("Windows chain trusted") : AppText.Text("Chain requires attention");
    public string MpassCompatibility
    {
        get
        {
            var capabilities = CertificateSigningCapabilities.Inspect(Certificate);
            return !capabilities.SupportsXades ? AppText.Text("MPass authentication requires an RSA certificate. This certificate can still be used with supported PDF operations.")
                : !capabilities.HasMpassIdentity ? AppText.Text("The subject SERIALNUMBER identity required by MPass is missing. This certificate remains available for other signing operations.")
                : AppText.Text("RSA signing and the required identity attribute are present. MPass independently validates certificate trust, identity and authentication policy.");
        }
    }
    public bool UseForSigning { get => visible && enabled; set { visible = enabled = value; Changed(); } }
    public bool Visible => UseForSigning;
    public bool Enabled => UseForSigning;
    public bool CanDeleteFromWindows => Certificate.ProviderId == "MSCSP";
    public bool IsIndependentToken => Certificate.ProviderId?.StartsWith("PCSC:EPASS2003:", StringComparison.Ordinal) == true;
    public bool CanChangePin => Certificate.ProviderId?.StartsWith("PKCS11:", StringComparison.Ordinal) == true;
    public bool MatchesSearch(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        string text = query.Trim();
        string hash = new(text.Where(character => !char.IsWhiteSpace(character) && character != ':').ToArray());
        return DisplayName.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || SubjectName.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || IssuerName.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || (Certificate.SubjectDN?.Contains(text, StringComparison.CurrentCultureIgnoreCase) ?? false)
            || (Certificate.IssuerDN?.Contains(text, StringComparison.CurrentCultureIgnoreCase) ?? false)
            || (hash.Length > 0 && (Sha256.Contains(hash, StringComparison.OrdinalIgnoreCase)
                || Sha1.Contains(hash, StringComparison.OrdinalIgnoreCase)));
    }
}

[Bindable]
public sealed class AppearanceProfileItem(SignatureAppearanceProfile profile)
{
    public string Id => profile.Id;
    public string Name => profile.Name;
    public PdfSignatureAppearanceOptions Appearance => profile.Appearance;
    public bool IsActive => profile.IsActive;
}
