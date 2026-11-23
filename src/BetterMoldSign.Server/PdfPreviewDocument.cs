using System.IO;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace BetterMoldSign.Server;

internal sealed class PdfPreviewDocument : IDisposable
{
    private readonly InMemoryRandomAccessStream source;
    private PdfDocument? document;

    private PdfPreviewDocument(InMemoryRandomAccessStream source, PdfDocument document)
    {
        this.source = source;
        this.document = document;
    }

    public int PageCount => checked((int)(document?.PageCount ?? 0));
    public (double Width, double Height) PageSizeInPoints(int index)
    {
        using var page = document!.GetPage(checked((uint)index));
        return (page.Size.Width * 72 / 96, page.Size.Height * 72 / 96);
    }

    public static async Task<PdfPreviewDocument> OpenAsync(byte[] pdfBytes)
    {
        var source = new InMemoryRandomAccessStream();
        try
        {
            using (var writer = new DataWriter(source))
            {
                writer.WriteBytes(pdfBytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            source.Seek(0);
            var document = await PdfDocument.LoadFromStreamAsync(source);
            if (document.PageCount == 0) throw new InvalidDataException("The PDF has no pages.");
            return new PdfPreviewDocument(source, document);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    public async Task<BitmapSource> RenderPageAsync(int index)
    {
        if (index < 0 || index >= PageCount) throw new ArgumentOutOfRangeException(nameof(index));
        using var page = document!.GetPage(checked((uint)index));
        double scale = Math.Min(1200d / page.Size.Width, 1700d / page.Size.Height);
        var options = new PdfPageRenderOptions
        {
            BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
            DestinationWidth = checked((uint)Math.Max(1, Math.Round(page.Size.Width * scale))),
            DestinationHeight = checked((uint)Math.Max(1, Math.Round(page.Size.Height * scale)))
        };
        using var rendered = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(rendered, options);
        rendered.Seek(0);
        using var reader = new DataReader(rendered.GetInputStreamAt(0));
        uint length = await reader.LoadAsync(checked((uint)rendered.Size));
        byte[] png = new byte[checked((int)length)];
        reader.ReadBytes(png);

        using var bytes = new MemoryStream(png, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = bytes;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    public void Dispose()
    {
        document = null;
        source.Dispose();
    }
}
