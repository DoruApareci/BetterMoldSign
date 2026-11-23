namespace BetterMoldSign.Core;

public static class SignatureAppearancePresets
{
    public const string MoldSignStyleId = "builtin-moldsign-style";
    public static PdfSignatureAppearanceOptions MoldSignStyle() => new()
    {
        X = 0.05, Y = 0.80, Width = 0.28, Height = 0.07, WidthMillimetres = 58.8, HeightMillimetres = 20.79,
        FontSize = 10, FontFamily = "Times New Roman",
        ShowSignerName = true, ShowSignedDate = true, ShowIssuer = false, CustomText = "", Reason = "MoldSign Signature",
        Location = "Moldova", FooterText = "MOLDOVA EUROPEANĂ", FooterBox = true, ShowBorder = false,
        LogoPosition = "Right", TextColor = "#000000", BackgroundColor = "#FFFFFF", BorderColor = "#000000"
    };

    internal static byte[] ReadCrest()
    {
        using var source = typeof(SignatureAppearancePresets).Assembly.GetManifestResourceStream("BetterMoldSign.MoldSignStyleCrest.png")
            ?? throw new InvalidDataException("The built-in signature artwork is missing.");
        using var output = new MemoryStream(); source.CopyTo(output); return output.ToArray();
    }
}
