using PdfSharp.Drawing;

namespace BetterMoldSign.Core;

public static class SignatureFonts
{
    public static void Validate(string family)
    {
        try { _ = new XFont(family, 10, XFontStyleEx.Regular); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new ArgumentException("This font is unavailable or cannot be embedded in a PDF. Choose another installed font.", nameof(family), error);
        }
    }
}
