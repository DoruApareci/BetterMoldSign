using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace BetterMoldSign.Desktop;

public sealed class HexColorBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try { return (Brush)new BrushConverter().ConvertFromInvariantString(value?.ToString() ?? "#FFFFFF")!; }
        catch (FormatException) { return Brushes.White; }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
