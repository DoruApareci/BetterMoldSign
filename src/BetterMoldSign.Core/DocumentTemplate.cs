using PdfSharp.Drawing;
using PdfSharp.Drawing.Layout;
using PdfSharp.Pdf;

namespace BetterMoldSign.Core;

public static class DocumentTemplate
{
    public static byte[] CreateLoremPdf()
    {
        using var document = new PdfDocument();
        document.Info.Title = "BetterMoldSign document preview sample";
        var page = document.AddPage();
        using (var graphics = XGraphics.FromPdfPage(page))
        {
            graphics.DrawString("Document preview", new XFont("Arial", 23, XFontStyleEx.Bold), XBrushes.Black, new XPoint(48, 68));
            graphics.DrawString("Disposable sample for signature placement", new XFont("Arial", 11), XBrushes.Gray, new XPoint(48, 93));
            // Traditional public-domain sample text; source: https://www.lipsum.com/.
            const string lorem = "Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore et dolore magna aliqua.";
            var formatter = new XTextFormatter(graphics);
            formatter.DrawString(string.Join("\n\n", Enumerable.Repeat(lorem, 9)), new XFont("Arial", 11), XBrushes.Black,
                new XRect(48, 128, page.Width.Point - 96, page.Height.Point - 240), XStringFormats.TopLeft);
            graphics.DrawString("Sample only. No agreement or government application is requested.", new XFont("Arial", 9), XBrushes.Gray,
                new XPoint(48, page.Height.Point - 40));
        }
        using var output = new MemoryStream();
        document.Save(output, closeStream: false);
        return output.ToArray();
    }
}
