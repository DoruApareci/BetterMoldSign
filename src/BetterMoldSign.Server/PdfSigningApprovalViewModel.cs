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
    private double pageWidthPoints = 210 * 72 / 25.4;
    private double pageHeightPoints = 297 * 72 / 25.4;

    private SignatureAppearanceProfile selectedAppearanceProfile;
    private PdfSigningCertificateChoice? selectedCertificate;

    public PdfSigningApprovalViewModel(string requester, X509Certificate2 certificate, byte[] pdfBytes, PdfSignatureAppearanceOptions defaults,
        IReadOnlyList<SignatureAppearanceProfile>? profiles = null, IReadOnlyList<PdfSigningCertificateChoice>? certificates = null)
    {
        this.pdfBytes = pdfBytes;
        Appearance = defaults.Copy();
        var choices = (profiles ?? []).Select(value => value with { Appearance = value.Appearance.Copy() }).ToList();
        string initial = JsonSerializer.Serialize(defaults);
        selectedAppearanceProfile = choices.FirstOrDefault(value => JsonSerializer.Serialize(value.Appearance) == initial)
            ?? new SignatureAppearanceProfile("", AppText.Text("Current request"), defaults.Copy(), false);
        if (!choices.Contains(selectedAppearanceProfile)) choices.Insert(0, selectedAppearanceProfile);
        AppearanceProfiles = choices.AsReadOnly();
        Requester = requester;
        CertificateName = certificate.GetNameInfo(X509NameType.SimpleName, false);
        CertificateIssuer = certificate.GetNameInfo(X509NameType.SimpleName, true);
        CertificateExpiry = certificate.NotAfter.ToString("yyyy-MM-dd");
        CertificateId = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        Certificates = certificates ?? [];
        selectedCertificate = Certificates.FirstOrDefault(value => value.Sha256 == CertificateId);
        DocumentHash = Convert.ToHexString(SHA256.HashData(pdfBytes));
        PreviousPageCommand = new AsyncUiCommand(() => MovePageAsync(-1), () => !rendering && !disposed && PageIndex > 0 && preview is not null);
        NextPageCommand = new AsyncUiCommand(() => MovePageAsync(1), () => !rendering && !disposed && PageIndex + 1 < PageCount && preview is not null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<PdfSigningCertificateChoice> Certificates { get; }
    public bool HasCertificateChoices => Certificates.Count > 0;
    public bool CanSelectCertificate => HasCertificateChoices && !rendering && !disposed;
    public PdfSigningCertificateChoice? SelectedCertificate
    {
        get => selectedCertificate;
        set
        {
            if (!CanSelectCertificate || value is null || !Certificates.Contains(value) || value == selectedCertificate) return;
            selectedCertificate = value;
            CertificateName = value.Name; CertificateIssuer = value.Issuer; CertificateExpiry = value.Expiry; CertificateId = value.Sha256;
            pinReady = !value.RequiresPin;
            Changed(); Changed(nameof(CertificateName)); Changed(nameof(CertificateIssuer)); Changed(nameof(CertificateExpiry)); Changed(nameof(CertificateId));
            Changed(nameof(CanApprove)); RefreshStamp();
        }
    }
    public PdfSignatureAppearanceOptions Appearance { get; private set; }
    public IReadOnlyList<SignatureAppearanceProfile> AppearanceProfiles { get; }
    public bool HasProfileChoices => AppearanceProfiles.Any(value => value.Id.Length > 0);
    public bool CanSelectAppearanceProfile => HasProfileChoices && !rendering && !disposed && PageImage is not null;
    public SignatureAppearanceProfile SelectedAppearanceProfile
    {
        get => selectedAppearanceProfile;
        set
        {
            if (!CanSelectAppearanceProfile || value is null || !AppearanceProfiles.Contains(value)
                || value == selectedAppearanceProfile && string.IsNullOrEmpty(Error)) return;
            var next = value.Appearance.Copy();
            (double Width, double Height) size;
            try { next.Validate(); size = next.SizeOnPage(pageWidthPoints, pageHeightPoints); }
            catch (Exception failure) when (failure is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
            {
                profileError = AppText.Text("This signature profile could not be used. Check its appearance settings and image in App configuration.");
                Changed(nameof(Error)); Changed(nameof(CanApprove));
                return;
            }
            // Changing style keeps the page and placement already reviewed for this request.
            next.PageNumber = PageIndex + 1;
            next.X = Math.Min(Appearance.X, 1 - size.Width);
            next.Y = Math.Min(Appearance.Y, 1 - size.Height);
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
    public string CertificateName { get; private set; }
    public string CertificateIssuer { get; private set; }
    public string CertificateExpiry { get; private set; }
    public string CertificateId { get; private set; }
    public string DocumentHash { get; }
    public int DocumentLength => pdfBytes.Length;
    public string LogoImagePath => Appearance.LogoImagePath ?? "";
    public int PageCount => preview?.PageCount ?? 0;
    public int PageIndex { get => pageIndex; private set { pageIndex = value; Changed(); Changed(nameof(PageLabel)); RefreshStamp(); RefreshNavigation(); } }
    public string PageLabel => PageCount == 0 ? AppText.Text("Page —") : AppText.Format("Page {0} of {1}", PageIndex + 1, PageCount);
    public BitmapSource? PageImage { get => pageImage; private set { pageImage = value; Changed(); Changed(nameof(PreviewWidth)); Changed(nameof(PreviewHeight)); RefreshStamp(); } }
    public double PreviewWidth => PageImage?.PixelWidth ?? 0;
    public double PreviewHeight => PageImage?.PixelHeight ?? 0;
    public double StampLeft => Appearance.X * PreviewWidth;
    public double StampTop => Appearance.Y * PreviewHeight;
    public double StampWidth => Appearance.SizeOnPage(pageWidthPoints, pageHeightPoints).Width * PreviewWidth;
    public double StampHeight => Appearance.SizeOnPage(pageWidthPoints, pageHeightPoints).Height * PreviewHeight;
    public double StampFontSize => Math.Max(0.1, Appearance.FontSize * PreviewWidth / pageWidthPoints);
    public System.Windows.Thickness StampPadding => new(Math.Max(2, Appearance.FontSize * 0.25) * PreviewWidth / pageWidthPoints);
    public double LetteringWidth => Math.Max(1, StampWidth - 2 * StampPadding.Left - (HasLogo && Appearance.LogoPosition is "Left" or "Right" ? LogoWidth + 6 : 0));
    public IReadOnlyList<SignatureTextLine> PreviewLines => Appearance.FormatLines(CertificateName, CertificateIssuer, DateTimeOffset.Now);
    public string PreviewText => Appearance.FormatText(CertificateName, CertificateIssuer, DateTimeOffset.Now);
    public bool HasLogo => !string.IsNullOrWhiteSpace(LogoImagePath);
    public bool HasFooter => !string.IsNullOrWhiteSpace(Appearance.FooterText);
    public double LogoWidth => Math.Max(1, StampWidth - 2 * StampPadding.Left) * (Appearance.LogoPosition is "Left" or "Right" ? 0.28 : 1);
    public double LogoHeight => Math.Max(1, StampHeight - 2 * StampPadding.Top - 6) * (Appearance.LogoPosition is "Left" or "Right" ? 1 : 0.28);
    public System.Windows.Controls.Dock LogoDock => Appearance.LogoPosition switch { "Right" => System.Windows.Controls.Dock.Right, "Top" => System.Windows.Controls.Dock.Top, "Bottom" => System.Windows.Controls.Dock.Bottom, _ => System.Windows.Controls.Dock.Left };
    public System.Windows.Thickness StampBorderThickness => new(Appearance.ShowBorder ? 1 : 0);
    public System.Windows.Thickness FooterBorderThickness => new(Appearance.FooterBox ? 1 : 0);
    public string Error { get => string.IsNullOrEmpty(profileError) ? error : profileError; private set { error = value; Changed(); Changed(nameof(CanApprove)); } }
    private bool pinReady = true;
    public bool PinReady { get => pinReady; set { pinReady = value; Changed(nameof(CanApprove)); } }
    public bool CanApprove => PinReady && (!HasCertificateChoices || SelectedCertificate is not null) && !rendering && !disposed && PageImage is not null && string.IsNullOrEmpty(Error);
    public bool AppearanceEnabled { get => Appearance.Enabled; set { Appearance.Enabled = value; Changed(); } }
    public AsyncUiCommand PreviousPageCommand { get; }
    public AsyncUiCommand NextPageCommand { get; }

    // Localized labels for the approval window; bound from XAML so switching the saved language localizes this dialog too.
    public string WindowTitle => AppText.Text("Review PDF signature");
    public string HeadingText => AppText.Text("Review signature request");
    public string DescriptionText => AppText.Text("A PDF signature was requested by the local signing client. Choose the page and drag the visible stamp.");
    public string RequestedByLabel => AppText.Text("Requested by: ");
    public string BytesLabel => AppText.Text(" bytes");
    public string ApprovalBadgeText => AppText.Text("LOCAL APPROVAL REQUIRED");
    public string CertificateLabel => AppText.Text("Signing _certificate");
    public string CertificateToolTip => AppText.Text("Choose the certificate that signs this document. Changing it clears any entered PIN.");
    public string ProfileLabel => AppText.Text("Signature _profile");
    public string ProfileToolTip => AppText.Text("Change the appearance for this signature only. Your saved default stays unchanged.");
    public string PreviewZoomName => AppText.Text("Preview zoom");
    public string FitPageText => AppText.Text("Fit page");
    public string ZoomInText => AppText.Text("Zoom in");
    public string ZoomOutText => AppText.Text("Zoom out");
    public string PreviousText => AppText.Text("Previous page");
    public string NextText => AppText.Text("Next page");
    public string PreviewToolTip => AppText.Text("Ctrl + wheel to zoom. Drag with Ctrl + left button or the middle button to pan.");
    public string StampToolTip => AppText.Text("Drag to set signature position");
    public string AppearanceText => AppText.Text("Show visible signature appearance");
    public string AppearanceNoteText => AppText.Text("The stamp is visual. PDF signature validity is checked cryptographically.");
    public string IssuerLabel => AppText.Text("Issuer: ");
    public string ExpiresDetailLabel => AppText.Text("   Expires: ");
    public string ExpiresLabel => AppText.Text("Expires: ");
    public string CertificateShaLabel => AppText.Text("Certificate SHA-256: ");
    public string DocumentShaLabel => AppText.Text("Document SHA-256: ");
    public string TokenPinLabel => AppText.Text("_Token PIN");
    public string CancelText => AppText.Text("Cancel");
    public string ApproveText => AppText.Text("Approve and sign");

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
        catch (Exception ex) { Error = AppText.Format("The PDF preview could not be loaded: {0}", ex.Message); }
        finally { SetRendering(false); }
    }

    public void PlaceStamp(double x, double y)
    {
        if (rendering || disposed || PreviewWidth <= 0 || PreviewHeight <= 0) return;
        var size = Appearance.SizeOnPage(pageWidthPoints, pageHeightPoints);
        Appearance.X = Math.Clamp(x / PreviewWidth, 0, 1 - size.Width);
        Appearance.Y = Math.Clamp(y / PreviewHeight, 0, 1 - size.Height);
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
            Error = AppText.Text("Rendering PDF page…");
            PageImage = null;
            (pageWidthPoints, pageHeightPoints) = preview!.PageSizeInPoints(PageIndex);
            var geometry = Appearance.ForPage(pageWidthPoints, pageHeightPoints);
            Appearance.X = geometry.X; Appearance.Y = geometry.Y;
            BitmapSource image = await preview!.RenderPageAsync(PageIndex);
            if (disposed) return;
            PageImage = image;
            Changed(nameof(CanApprove));
            Error = "";
        }
        catch (Exception ex) { PageImage = null; Error = AppText.Format("This page could not be rendered: {0}", ex.Message); }
    }

    private void RefreshStamp()
    {
        Changed(nameof(StampLeft)); Changed(nameof(StampTop)); Changed(nameof(StampWidth)); Changed(nameof(StampHeight));
        Changed(nameof(StampFontSize)); Changed(nameof(PreviewText)); Changed(nameof(LogoWidth)); Changed(nameof(LogoHeight));
        Changed(nameof(PreviewLines)); Changed(nameof(StampPadding)); Changed(nameof(LetteringWidth));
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
        Changed(nameof(CanSelectCertificate));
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
