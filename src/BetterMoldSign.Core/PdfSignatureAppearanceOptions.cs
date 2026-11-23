namespace BetterMoldSign.Core;

public sealed class PdfSignatureAppearanceOptions
{
    public bool Enabled { get; set; } = true;
    public int PageNumber { get; set; } = -1;
    public double X { get; set; } = 0.03696;
    public double Y { get; set; } = 0.9145;
    public double Width { get; set; } = 0.329;
    public double Height { get; set; } = 0.0665;
    public bool ShowSignerName { get; set; } = true;
    public bool ShowSignedDate { get; set; } = true;
    public bool ShowIssuer { get; set; }
    public string CustomText { get; set; } = "Electronic signature";
    public string BackgroundColor { get; set; } = "#FFFFFF";
    public string BorderColor { get; set; } = "#64748B";
    public string TextColor { get; set; } = "#172033";
    public double FontSize { get; set; } = 8;
    public string? LogoImagePath { get; set; }
    public string LogoPosition { get; set; } = "Left";
    public string FontFamily { get; set; } = "Arial";
    public bool ShowBorder { get; set; } = true;
    public string Reason { get; set; } = "";
    public string Location { get; set; } = "";
    public string FooterText { get; set; } = "";
    public bool FooterBox { get; set; }

    public string FormatText(string signer, string issuer, DateTimeOffset time) => string.Join(Environment.NewLine,
        new[] { ShowSignerName ? "Digitally signed by " + signer : null, ShowSignedDate ? $"Date: {time:yyyy.MM.dd HH:mm:ss zzz}" : null,
            ShowIssuer ? "Issuer: " + issuer : null, string.IsNullOrWhiteSpace(Reason) ? null : "Reason: " + Reason,
            string.IsNullOrWhiteSpace(Location) ? null : "Location: " + Location, CustomText }.Where(value => !string.IsNullOrWhiteSpace(value)));

    public PdfSignatureAppearanceOptions Copy() => (PdfSignatureAppearanceOptions)MemberwiseClone();

    public void Validate()
    {
        if (LogoPosition is not ("Left" or "Right" or "Top" or "Bottom") || FontFamily is not ("Arial" or "Times New Roman"))
            throw new ArgumentException("Choose a supported signature image position and font.");
        if (Reason is null || Location is null || FooterText is null || Reason.Length > 120 || Location.Length > 120 || FooterText.Length > 80
            || Reason.Any(char.IsControl) || Location.Any(char.IsControl) || FooterText.Any(char.IsControl))
            throw new ArgumentException("Signature reason, location and footer must be short single-line text.");
        if (PageNumber < -1 || PageNumber == 0 || !double.IsFinite(X) || !double.IsFinite(Y) ||
            !double.IsFinite(Width) || !double.IsFinite(Height) || X < 0 || Y < 0 ||
            Width is <= 0 or > 1 || Height is <= 0 or > 1 || X + Width > 1 || Y + Height > 1 ||
            !double.IsFinite(FontSize) || FontSize is < 5 or > 22)
            throw new ArgumentException("The PDF signature appearance has invalid size, position, or font settings.");
        foreach (string color in new[] { BackgroundColor, BorderColor, TextColor })
            if (color is null || color.Length != 7 || color[0] != '#' ||
                !uint.TryParse(color.AsSpan(1), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                throw new ArgumentException("Signature colors must use #RRGGBB notation.");
        if ((CustomText?.Length ?? 0) > 160) throw new ArgumentException("PDF signature text must contain 160 characters or fewer.");
        if (Enabled && !string.IsNullOrWhiteSpace(LogoImagePath))
        {
            if (!Path.IsPathFullyQualified(LogoImagePath)) throw new ArgumentException("The signature image path must be absolute.");
            var image = new FileInfo(LogoImagePath);
            if (!image.Exists || image.Length is <= 0 or > 2_000_000)
                throw new ArgumentException("The signature image must exist and be no larger than 2 MB.");
            if (!new[] { ".png", ".jpg", ".jpeg" }.Contains(image.Extension, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("The signature image must be PNG or JPEG.");
        }
    }
}
