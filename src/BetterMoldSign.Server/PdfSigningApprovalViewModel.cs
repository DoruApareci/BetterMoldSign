using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Media.Imaging;
using System.Text.Json;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

internal sealed class PdfSigningApprovalViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly byte[] pdfBytes;
    private PdfPreviewDocument? preview;
    private BitmapSource? pageImage;
    private int pageIndex;
    private bool rendering;
    private bool disposed;
    private string error = "Loading PDF preview…";
    private string profileError = "";

    private SignatureAppearanceProfile selectedAppearanceProfile;

    public PdfSigningApprovalViewModel(string requester, X509Certificate2 certificate, byte[] pdfBytes, PdfSignatureAppearanceOptions defaults,
        IReadOnlyList<SignatureAppearanceProfile>? profiles = null)
    {
        this.pdfBytes = pdfBytes;
        Appearance = defaults.Copy();
        var choices = (profiles ?? []).Select(value => value with { Appearance = value.Appearance.Copy() }).ToList();
        string initial = JsonSerializer.Serialize(defaults);
        selectedAppearanceProfile = choices.FirstOrDefault(value => JsonSerializer.Serialize(value.Appearance) == initial)
            ?? new SignatureAppearanceProfile("", "Current request", defaults.Copy(), false);
        if (!choices.Contains(selectedAppearanceProfile)) choices.Insert(0, selectedAppearanceProfile);
        AppearanceProfiles = choices.AsReadOnly();
        Requester = requester;
        CertificateName = certificate.GetNameInfo(X509NameType.SimpleName, false);
        CertificateIssuer = certificate.GetNameInfo(X509NameType.SimpleName, true);
        CertificateExpiry = certificate.NotAfter.ToString("yyyy-MM-dd");
        CertificateId = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        DocumentHash = Convert.ToHexString(SHA256.HashData(pdfBytes));
        PreviousPageCommand = new AsyncUiCommand(() => MovePageAsync(-1), () => !rendering && !disposed && PageIndex > 0 && preview is not null);
        NextPageCommand = new AsyncUiCommand(() => MovePageAsync(1), () => !rendering && !disposed && PageIndex + 1 < PageCount && preview is not null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public PdfSignatureAppearanceOptions Appearance { get; private set; }
    public IReadOnlyList<SignatureAppearanceProfile> AppearanceProfiles { get; }
    public bool HasProfileChoices => AppearanceProfiles.Count > 1;
    public bool CanSelectAppearanceProfile => HasProfileChoices && !rendering && !disposed && PageImage is not null;
    public SignatureAppearanceProfile SelectedAppearanceProfile
    {
        get => selectedAppearanceProfile;
        set
        {
            if (!CanSelectAppearanceProfile || value is null || !AppearanceProfiles.Contains(value)
                || value == selectedAppearanceProfile && string.IsNullOrEmpty(Error)) return;
            var next = value.Appearance.Copy();
            try { next.Validate(); }
            catch (Exception failure) when (failure is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
            {
                profileError = "This signature profile could not be used. Check its appearance settings and image in App configuration.";
                Changed(nameof(Error)); Changed(nameof(CanApprove));
                return;
            }
            // Changing style keeps the page and placement already reviewed for this request.
            next.PageNumber = PageIndex + 1;
            next.X = Math.Min(Appearance.X, 1 - next.Width);
            next.Y = Math.Min(Appearance.Y, 1 - next.Height);
            Appearance = next;
            selectedAppearanceProfile = value;
            Changed(); Changed(nameof(Appearance)); Changed(nameof(AppearanceEnabled));
            Changed(nameof(LogoImagePath)); Changed(nameof(HasLogo)); Changed(nameof(HasFooter)); Changed(nameof(LogoDock));
            Changed(nameof(StampBorderThickness)); Changed(nameof(FooterBorderThickness));
            RefreshStamp();
            profileError = "";
            Error = "";
        }
    }
    public string Requester { get; }
    public string CertificateName { get; }
    public string CertificateIssuer { get; }
    public string CertificateExpiry { get; }
    public string CertificateId { get; }
    public string DocumentHash { get; }
    public int DocumentLength => pdfBytes.Length;
    public string LogoImagePath => Appearance.LogoImagePath ?? "";
    public int PageCount => preview?.PageCount ?? 0;
    public int PageIndex { get => pageIndex; private set { pageIndex = value; Changed(); Changed(nameof(PageLabel)); RefreshStamp(); RefreshNavigation(); } }
    public string PageLabel => PageCount == 0 ? "Page —" : $"Page {PageIndex + 1} of {PageCount}";
    public BitmapSource? PageImage { get => pageImage; private set { pageImage = value; Changed(); Changed(nameof(PreviewWidth)); Changed(nameof(PreviewHeight)); RefreshStamp(); } }
    public double PreviewWidth => PageImage?.PixelWidth ?? 0;
    public double PreviewHeight => PageImage?.PixelHeight ?? 0;
    public double StampLeft => Appearance.X * PreviewWidth;
    public double StampTop => Appearance.Y * PreviewHeight;
    public double StampWidth => Appearance.Width * PreviewWidth;
    public double StampHeight => Appearance.Height * PreviewHeight;
    public double StampFontSize => Math.Clamp(Appearance.FontSize * PreviewWidth / 595d, 8, 24);
    public string PreviewText => Appearance.FormatText(CertificateName, CertificateIssuer, DateTimeOffset.Now);
    public bool HasLogo => !string.IsNullOrWhiteSpace(LogoImagePath);
    public bool HasFooter => !string.IsNullOrWhiteSpace(Appearance.FooterText);
    public double LogoWidth => Appearance.LogoPosition is "Left" or "Right" ? StampWidth * 0.28 : StampWidth;
    public double LogoHeight => Appearance.LogoPosition is "Left" or "Right" ? StampHeight * 0.9 : StampHeight * 0.28;
    public System.Windows.Controls.Dock LogoDock => Appearance.LogoPosition switch { "Right" => System.Windows.Controls.Dock.Right, "Top" => System.Windows.Controls.Dock.Top, "Bottom" => System.Windows.Controls.Dock.Bottom, _ => System.Windows.Controls.Dock.Left };
    public System.Windows.Thickness StampBorderThickness => new(Appearance.ShowBorder ? 1 : 0);
    public System.Windows.Thickness FooterBorderThickness => new(Appearance.FooterBox ? 1 : 0);
    public string Error { get => string.IsNullOrEmpty(profileError) ? error : profileError; private set { error = value; Changed(); Changed(nameof(CanApprove)); } }
    private bool pinReady = true;
    public bool PinReady { get => pinReady; set { pinReady = value; Changed(nameof(CanApprove)); } }
    public bool CanApprove => PinReady && !rendering && !disposed && PageImage is not null && string.IsNullOrEmpty(Error);
    public bool AppearanceEnabled { get => Appearance.Enabled; set { Appearance.Enabled = value; Changed(); } }
    public AsyncUiCommand PreviousPageCommand { get; }
    public AsyncUiCommand NextPageCommand { get; }

    public async Task LoadAsync()
    {
        if (disposed || rendering) return;
        SetRendering(true);
        try
        {
            Appearance.Validate();
            preview = await PdfPreviewDocument.OpenAsync(pdfBytes);
            if (disposed) return;
            int preferred = Appearance.PageNumber == -1 ? preview.PageCount - 1 : Appearance.PageNumber - 1;
            PageIndex = Math.Clamp(preferred, 0, preview.PageCount - 1);
            Appearance.PageNumber = PageIndex + 1;
            await RenderCurrentPageAsync();
        }
        catch (Exception ex) { Error = $"The PDF preview could not be loaded: {ex.Message}"; }
        finally { SetRendering(false); }
    }

    public void PlaceStamp(double x, double y)
    {
        if (rendering || disposed || PreviewWidth <= 0 || PreviewHeight <= 0) return;
        Appearance.X = Math.Clamp(x / PreviewWidth, 0, 1 - Appearance.Width);
        Appearance.Y = Math.Clamp(y / PreviewHeight, 0, 1 - Appearance.Height);
        RefreshStamp();
    }

    private async Task MovePageAsync(int delta)
    {
        if (rendering || disposed || preview is null) return;
        int target = Math.Clamp(PageIndex + delta, 0, PageCount - 1);
        if (target == PageIndex) return;
        SetRendering(true);
        try
        {
            PageIndex = target;
            Appearance.PageNumber = PageIndex + 1;
            await RenderCurrentPageAsync();
        }
        finally { SetRendering(false); }
    }

    private async Task RenderCurrentPageAsync()
    {
        try
        {
            Error = "Rendering PDF page…";
            PageImage = null;
            BitmapSource image = await preview!.RenderPageAsync(PageIndex);
            if (disposed) return;
            PageImage = image;
            Changed(nameof(CanApprove));
            Error = "";
        }
        catch (Exception ex) { PageImage = null; Error = $"This page could not be rendered: {ex.Message}"; }
    }

    private void RefreshStamp()
    {
        Changed(nameof(StampLeft)); Changed(nameof(StampTop)); Changed(nameof(StampWidth)); Changed(nameof(StampHeight));
        Changed(nameof(StampFontSize)); Changed(nameof(PreviewText)); Changed(nameof(LogoWidth)); Changed(nameof(LogoHeight));
    }

    private void RefreshNavigation()
    {
        PreviousPageCommand.Refresh(); NextPageCommand.Refresh();
    }

    private void SetRendering(bool value)
    {
        rendering = value;
        if (disposed && !rendering) { preview?.Dispose(); preview = null; }
        Changed(nameof(CanApprove));
        Changed(nameof(CanSelectAppearanceProfile));
        RefreshNavigation();
    }

    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    public void Dispose()
    {
        disposed = true;
        if (!rendering) { preview?.Dispose(); preview = null; }
        Changed(nameof(CanApprove));
        Changed(nameof(CanSelectAppearanceProfile));
        RefreshNavigation();
    }
}
