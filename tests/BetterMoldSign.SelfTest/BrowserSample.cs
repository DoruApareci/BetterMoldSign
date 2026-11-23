using System.IO;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

internal static class BrowserSample
{
    public static void Create()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
        using var document = new PdfDocument();
        document.Info.Title = "BetterMoldSign disposable compatibility test";
        var page = document.AddPage();
        using (var graphics = XGraphics.FromPdfPage(page))
        {
            var font = new XFont("Arial", 12);
            string[] lines = [
                "BetterMoldSign controlled MSign compatibility test",
                "Disposable technical sample only.",
                "No agreement, declaration, government application or authentication is requested.",
                "The signature tests local middleware and MSign interoperability.",
                "Created UTC: " + DateTimeOffset.UtcNow.ToString("O")
            ];
            for (int index = 0; index < lines.Length; index++)
                graphics.DrawString(lines[index], font, XBrushes.Black, new XPoint(40, 60 + index * 24));
        }
        string directory = Path.GetFullPath("artifacts/browser-test");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "sample.pdf");
        document.Save(path);
        using var verified = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        if (verified.PageCount != 1) throw new InvalidOperationException("The disposable PDF sample did not round-trip.");
        Console.WriteLine("Created unsigned technical sample: " + path);
    }
}
