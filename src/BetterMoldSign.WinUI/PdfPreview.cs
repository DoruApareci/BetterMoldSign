using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace BetterMoldSign.WinUI;

internal sealed class PdfPreview(InMemoryRandomAccessStream source, PdfDocument document) : IDisposable
{
    public int PageCount => checked((int)document.PageCount);
    public static async Task<PdfPreview> OpenAsync(byte[] bytes)
    {
        var source = new InMemoryRandomAccessStream();
        try
        {
            using (var writer = new DataWriter(source)) { writer.WriteBytes(bytes); await writer.StoreAsync(); writer.DetachStream(); }
            source.Seek(0);
            return new PdfPreview(source, await PdfDocument.LoadFromStreamAsync(source));
        }
        catch { source.Dispose(); throw; }
    }
    public async Task<(BitmapImage Image, double Width, double Height)> RenderAsync(int index)
    {
        using var page = document.GetPage(checked((uint)index));
        double scale = Math.Min(1200 / page.Size.Width, 1700 / page.Size.Height);
        using var output = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(output, new PdfPageRenderOptions { BitmapEncoderId = BitmapEncoder.PngEncoderId, DestinationWidth = checked((uint)Math.Max(1, page.Size.Width * scale)), DestinationHeight = checked((uint)Math.Max(1, page.Size.Height * scale)) });
        output.Seek(0);
        var image = new BitmapImage(); await image.SetSourceAsync(output);
        return (image, page.Size.Width * 72 / 96, page.Size.Height * 72 / 96);
    }
    public void Dispose() => source.Dispose();
}
