using System.ComponentModel;
using BetterMoldSign.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private UIElement TrayColorEditor(string title, string property, Func<string> color)
    {
        string shownTitle = AppText.Text(title);
        var editor = (Expander)ColorEditor(shownTitle, property);
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var image = new Image { Width = 32, Height = 32 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(image, AppText.Format("{0} tray icon preview", shownTitle));
        header.Children.Add(image); header.Children.Add(new TextBlock { Text = shownTitle, FontSize = 17, VerticalAlignment = VerticalAlignment.Center });
        editor.Header = header;
        int generation = 0;
        async Task Refresh()
        {
            int current = ++generation;
            try
            {
                using var icon = TrayIcon.CreateImage(System.Drawing.ColorTranslator.FromHtml(color()));
                using var bitmap = icon.ToBitmap();
                using var encoded = new MemoryStream(); bitmap.Save(encoded, System.Drawing.Imaging.ImageFormat.Png);
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream)) { writer.WriteBytes(encoded.ToArray()); await writer.StoreAsync(); writer.DetachStream(); }
                stream.Seek(0); var source = new BitmapImage(); await source.SetSourceAsync(stream);
                if (current == generation) image.Source = source;
            }
            catch (ArgumentException) { }
        }
        async void Changed(object? sender, PropertyChangedEventArgs args) { if (args.PropertyName == property) await Refresh(); }
        editor.Loaded += async (_, _) => { viewModel.PropertyChanged += Changed; await Refresh(); };
        editor.Unloaded += (_, _) => { ++generation; viewModel.PropertyChanged -= Changed; };
        return editor;
    }
}
