using BetterMoldSign.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private ComboBox LanguagePicker()
    {
        var choices = new[] { new LanguageChoice("en", "English"), new LanguageChoice("ro", "Română"), new LanguageChoice("ru", "Русский") };
        var picker = new ComboBox { Header = AppText.Text("Language"), ItemsSource = choices,
            DisplayMemberPath = nameof(LanguageChoice.Name), SelectedValuePath = nameof(LanguageChoice.Code), Width = 260 };
        Bind(picker, ComboBox.SelectedValueProperty, nameof(viewModel.LanguagePreference));
        Bind(picker, Control.IsEnabledProperty, nameof(viewModel.CanAct), BindingMode.OneWay);
        return picker;
    }
    [Bindable]
    public sealed record LanguageChoice(string Code, string Name);
}
