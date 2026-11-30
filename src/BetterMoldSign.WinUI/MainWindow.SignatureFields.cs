using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using BetterMoldSign.Core;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private UIElement SignatureTextFieldsEditor()
    {
        var panel = Stack();
        panel.Children.Add(Text(AppText.Text("Additional text rows")));
        ToolTipService.SetToolTip(panel, AppText.Text("Rows appear below the enabled name, date and issuer lines, sorted by position. Leave the key blank for plain text, such as a footer. Blank values are omitted."));
        var rows = Stack(); panel.Children.Add(rows);
        void Refresh()
        {
            rows.Children.Clear();
            foreach (var field in viewModel.TextFields.OrderBy(field => field.Position))
            {
                var row = Stack();
                var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var position = new NumberBox { Header = AppText.Text("Position"), Value = field.Position, Minimum = 1, Maximum = 32, SmallChange = 1, Width = 100 };
                position.ValueChanged += (_, args) => { if (double.IsFinite(args.NewValue)) { field.Position = (int)Math.Round(args.NewValue); viewModel.RefreshTextFields(); } };
                heading.Children.Add(position);
                var boxed = new CheckBox { Content = AppText.Text("Box"), IsChecked = field.Boxed, VerticalAlignment = VerticalAlignment.Bottom };
                ToolTipService.SetToolTip(boxed, AppText.Text("Draw a thin rectangle around this row, for example a boxed footer."));
                boxed.Checked += (_, _) => { field.Boxed = true; viewModel.RefreshTextFields(); };
                boxed.Unchecked += (_, _) => { field.Boxed = false; viewModel.RefreshTextFields(); }; heading.Children.Add(boxed);
                heading.Children.Add(IconButton(Symbol.Delete, "Remove text row", () => { viewModel.TextFields.Remove(field); viewModel.RefreshTextFields(); Refresh(); return Task.CompletedTask; }));
                row.Children.Add(heading);
                var key = new TextBox { Header = AppText.Text("Key / label"), Text = field.Key, MaxLength = 80, PlaceholderText = AppText.Text("Reason, Location, or blank") };
                key.TextChanged += (_, _) => { field.Key = key.Text; viewModel.RefreshTextFields(); }; row.Children.Add(key);
                var value = new TextBox { Header = AppText.Text("Value"), Text = field.Value, MaxLength = 160 };
                value.TextChanged += (_, _) => { field.Value = value.Text; viewModel.RefreshTextFields(); }; row.Children.Add(value);
                rows.Children.Add(new Border { Child = row, Padding = new Thickness(10), BorderThickness = new Thickness(1), BorderBrush = Brush("#808080"), CornerRadius = new CornerRadius(6) });
            }
        }
        Refresh();
        panel.Children.Add(Button(AppText.Text("Add text row"), () =>
        {
            if (viewModel.TextFields.Count >= 16) return Task.CompletedTask;
            int position = Enumerable.Range(1, 32).First(index => viewModel.TextFields.All(field => field.Position != index));
            viewModel.TextFields.Add(new SignatureTextField { Position = position });
            viewModel.RefreshTextFields(); Refresh(); return Task.CompletedTask;
        }));
        return panel;
    }

    private static readonly Lazy<Task<string[]>> availableSignatureFonts = new(() => Task.Run(() =>
    {
        using var installed = new System.Drawing.Text.InstalledFontCollection();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in installed.Families) { using (family) names.Add(family.Name); }
        // Resolve only the selected font; loading every installed font retains large PDF font caches.
        return names.Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
    }));

    private async Task LoadSignatureFontsAsync(ComboBox selector)
    {
        try
        {
            string[] fonts = await availableSignatureFonts.Value;
            string selected = viewModel.SignatureFontFamily;
            string? installed = fonts.FirstOrDefault(name => string.Equals(name, selected, StringComparison.OrdinalIgnoreCase));
            selector.ItemsSource = installed is not null ? fonts : fonts.Prepend(selected).ToArray();
            selector.SelectedItem = installed ?? selected;
        ToolTipService.SetToolTip(selector, AppText.Text("Installed Windows fonts. The selected font must support PDF embedding; unsupported fonts are rejected. Availability can differ on another PC."));
        }
        catch (Exception) { ToolTipService.SetToolTip(selector, AppText.Text("The installed font list could not be loaded. The current profile font is retained.")); }
    }
}
