namespace BetterMoldSign.Core;

public sealed class PdfSignatureAppearanceOptions
{
    public bool Enabled { get; set; } = true;
    public int PageNumber { get; set; } = -1;
    public double X { get; set; } = 0.03696;
    public double Y { get; set; } = 0.9145;
    public double Width { get; set; } = 0.329;
    public double Height { get; set; } = 0.0665;
    public double? WidthMillimetres { get; set; }
    public double? HeightMillimetres { get; set; }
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
    public List<SignatureTextField>? TextFields { get; set; }

    public List<SignatureTextField> GetTextFields()
    {
        if (TextFields is not null) return TextFields;
        var fields = new List<SignatureTextField>();
        void Add(string key, string? value, bool boxed = false)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields.Add(new() { Position = fields.Count + 1, Key = key, Value = value, Boxed = boxed });
        }
        Add("Reason", Reason); Add("Location", Location); Add("", CustomText); Add("", FooterText, FooterBox);
        return fields;
    }

    public IReadOnlyList<SignatureTextLine> FormatLines(string signer, string issuer, DateTimeOffset time)
    {
        var lines = new List<SignatureTextLine>();
        if (ShowSignerName) lines.Add(new("Digitally signed by " + signer));
        if (ShowSignedDate) lines.Add(new($"Date: {time:yyyy.MM.dd HH:mm:ss zzz}"));
        if (ShowIssuer) lines.Add(new("Issuer: " + issuer));
        foreach (var field in GetTextFields().OrderBy(value => value.Position))
            if (!string.IsNullOrWhiteSpace(field.Value)) lines.Add(new(
                string.IsNullOrWhiteSpace(field.Key) ? field.Value : field.Key.Trim() + ": " + field.Value, field.Boxed));
        return lines;
    }

    public string FormatText(string signer, string issuer, DateTimeOffset time) =>
        string.Join(Environment.NewLine, FormatLines(signer, issuer, time).Select(line => line.Text));

    public PdfSignatureAppearanceOptions Copy()
    {
        var copy = (PdfSignatureAppearanceOptions)MemberwiseClone();
        copy.TextFields = TextFields?.Select(field => field is null ? throw new ArgumentException("Signature rows cannot be empty.") : field with { }).ToList();
        return copy;
    }

    public PdfSignatureAppearanceOptions ForPage(double widthPoints, double heightPoints)
    {
        var copy = Copy();
        (copy.Width, copy.Height) = SizeOnPage(widthPoints, heightPoints);
        copy.X = Math.Clamp(X, 0, 1 - copy.Width);
        copy.Y = Math.Clamp(Y, 0, 1 - copy.Height);
        return copy;
    }

    public (double Width, double Height) SizeOnPage(double widthPoints, double heightPoints)
    {
        double resolvedWidth = Width, resolvedHeight = Height;
        if (WidthMillimetres is { } width && HeightMillimetres is { } height)
        {
            resolvedWidth = width * 72 / 25.4 / widthPoints;
            resolvedHeight = height * 72 / 25.4 / heightPoints;
        }
        if (!double.IsFinite(widthPoints) || !double.IsFinite(heightPoints) || widthPoints <= 0 || heightPoints <= 0
            || !double.IsFinite(resolvedWidth) || !double.IsFinite(resolvedHeight) || resolvedWidth is <= 0 or > 1 || resolvedHeight is <= 0 or > 1)
            throw new ArgumentException("The signature dimensions do not fit on this PDF page.");
        return (resolvedWidth, resolvedHeight);
    }

    public void Validate()
    {
        if (WidthMillimetres.HasValue != HeightMillimetres.HasValue
            || WidthMillimetres is { } mmWidth && (!double.IsFinite(mmWidth) || mmWidth is <= 0 or > 2000)
            || HeightMillimetres is { } mmHeight && (!double.IsFinite(mmHeight) || mmHeight is <= 0 or > 2000))
            throw new ArgumentException("Signature width and height must both be positive millimetre values.");
        if (TextFields is { } fields && (fields.Count > 16 || fields.Any(field => field is null || field.Position is < 1 or > 32
            || field.Key is null || field.Value is null || field.Key.Length > 80 || field.Value.Length > 160
            || field.Key.Any(char.IsControl) || field.Value.Any(char.IsControl))
            || fields.Select(field => field.Position).Distinct().Count() != fields.Count))
            throw new ArgumentException("Use up to 16 short single-line text rows with unique positions between 1 and 32.");
        if (LogoPosition is not ("Left" or "Right" or "Top" or "Bottom") || string.IsNullOrWhiteSpace(FontFamily)
            || FontFamily.Length > 120 || FontFamily.Any(char.IsControl) || FontFamily.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("Choose a supported signature image position and font family name.");
        if (Reason is null || Location is null || FooterText is null || Reason.Length > 120 || Location.Length > 120 || FooterText.Length > 80
            || Reason.Any(char.IsControl) || Location.Any(char.IsControl) || FooterText.Any(char.IsControl))
            throw new ArgumentException("Signature reason, location and footer must be short single-line text.");
        if (PageNumber < -1 || PageNumber == 0 || !double.IsFinite(X) || !double.IsFinite(Y) ||
            !double.IsFinite(Width) || !double.IsFinite(Height) || X < 0 || Y < 0 ||
            Width is <= 0 or > 1 || Height is <= 0 or > 1 || X > 1 || Y > 1 ||
            WidthMillimetres is null && (X + Width > 1 || Y + Height > 1) ||
            !double.IsFinite(FontSize) || FontSize is < 5 or > 22)
            throw new ArgumentException("The PDF signature appearance has invalid size, position, or font settings.");
        foreach (string color in new[] { BackgroundColor, BorderColor, TextColor })
            if (color is null || color.Length != 7 || color[0] != '#' ||
                !uint.TryParse(color.AsSpan(1), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                throw new ArgumentException("Signature colors must use #RRGGBB notation.");
        if ((CustomText?.Length ?? 0) > 160) throw new ArgumentException("PDF signature text must contain 160 characters or fewer.");
        if (Enabled) SignatureFonts.Validate(FontFamily);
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
