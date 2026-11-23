using BetterMoldSign.Core;

namespace BetterMoldSign.WinUI;

public sealed partial class MainViewModel
{
    private double previewWidthPoints = 210 * 72 / 25.4;
    private double previewHeightPoints = 297 * 72 / 25.4;
    public List<SignatureTextField> TextFields => Appearance.TextFields ??= Appearance.GetTextFields();
    public IReadOnlyList<SignatureTextLine> StampLines => Appearance.FormatLines(SelectedCertificate?.SubjectName ?? "Sample signer",
        SelectedCertificate?.IssuerName ?? "Sample certificate authority", DateTimeOffset.Now);
    public bool HasSignatureImage => !string.IsNullOrWhiteSpace(LogoPath);
    public string SignatureImageName => HasSignatureImage
        ? string.Equals(Path.GetDirectoryName(LogoPath), Path.Combine(Path.GetDirectoryName(databasePath)!, "cache"), StringComparison.OrdinalIgnoreCase)
            ? "Saved profile image" : Path.GetFileName(LogoPath)
        : "No image";
    public double WidthMillimetres
    {
        get => Appearance.WidthMillimetres ?? Appearance.Width * previewWidthPoints * 25.4 / 72;
        set
        {
            if (double.IsFinite(value))
            {
                Appearance.HeightMillimetres ??= HeightMillimetres;
                Appearance.WidthMillimetres = Math.Clamp(value, 1, previewWidthPoints * 25.4 / 72);
                ClampStampPlacement();
            }
            AppearanceChanged();
        }
    }
    public double HeightMillimetres
    {
        get => Appearance.HeightMillimetres ?? Appearance.Height * previewHeightPoints * 25.4 / 72;
        set
        {
            if (double.IsFinite(value))
            {
                Appearance.WidthMillimetres ??= WidthMillimetres;
                Appearance.HeightMillimetres = Math.Clamp(value, 1, previewHeightPoints * 25.4 / 72);
                ClampStampPlacement();
            }
            AppearanceChanged();
        }
    }
    public void RefreshTextFields() => AppearanceChanged(nameof(TextFields));
    public bool TrySetSignatureFont(string family)
    {
        try { SignatureFonts.Validate(family); SignatureFontFamily = family; return true; }
        catch (ArgumentException failure) { Error = failure.Message; return false; }
    }
    public void SetPreviewPageSize(double widthPoints, double heightPoints)
    {
        previewWidthPoints = widthPoints; previewHeightPoints = heightPoints;
        Changed(nameof(WidthMillimetres)); Changed(nameof(HeightMillimetres));
    }
    private (double Width, double Height) StampSize => Appearance.SizeOnPage(previewWidthPoints, previewHeightPoints);
    private void ClampStampPlacement()
    {
        if (Appearance.WidthMillimetres is { } width) Appearance.WidthMillimetres = Math.Min(width, previewWidthPoints * 25.4 / 72);
        if (Appearance.HeightMillimetres is { } height) Appearance.HeightMillimetres = Math.Min(height, previewHeightPoints * 25.4 / 72);
        var size = StampSize;
        Appearance.X = Math.Clamp(Appearance.X, 0, 1 - size.Width);
        Appearance.Y = Math.Clamp(Appearance.Y, 0, 1 - size.Height);
        Changed(nameof(LeftPercent)); Changed(nameof(TopPercent));
    }
}
