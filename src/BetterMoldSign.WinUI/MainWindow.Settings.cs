using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using BetterMoldSign.Core;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private UIElement Breadcrumbs(params (string Label, string Route)[] steps) =>
        Breadcrumbs(steps.Select(step => (step.Label, step.Route, true)).ToArray());

    private UIElement Breadcrumbs(params (string Label, string Route, bool Translate)[] steps)
    {
        parentRoute = steps.Length > 1 ? steps[^2].Route : null;
        var bar = new BreadcrumbBar { ItemsSource = steps.Select(step => step.Translate ? AppText.Text(step.Label) : step.Label).ToArray(), FontSize = 23 };
        bar.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><TextBlock Text='{Binding}' FontSize='24' FontWeight='SemiBold' TextTrimming='CharacterEllipsis' /></DataTemplate>");
        bar.ItemClicked += (_, args) => { if (args.Index >= 0 && args.Index < steps.Length - 1) Navigate(steps[args.Index].Route); };
        return bar;
    }

    private Button SettingsLink(string title, string description, Symbol symbol, Func<Task> action, bool translateTitle = true)
    {
        var content = new Grid { ColumnSpacing = 18, Padding = new Thickness(8) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(new SymbolIcon(symbol) { VerticalAlignment = VerticalAlignment.Center });
        var labels = new StackPanel { Spacing = 4 };
        string shownTitle = translateTitle ? AppText.Text(title) : title;
        labels.Children.Add(new TextBlock { Text = shownTitle, FontSize = 17 });
        labels.Children.Add(new TextBlock { Text = AppText.Text(description), TextWrapping = TextWrapping.Wrap, Opacity = 0.72 });
        Grid.SetColumn(labels, 1); content.Children.Add(labels);
        var arrow = new FontIcon { Glyph = "\uE76C", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 2); content.Children.Add(arrow);
        var button = Button(translateTitle ? AppText.Text(title) : title, action); button.Content = content;
        button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, shownTitle);
        return button;
    }

    private UIElement AppConfigurationPage()
    {
        var panel = Stack(); panel.Children.Add(Heading(AppText.Text("App configuration")));
        panel.Children.Add(SettingsLink("Appearance", "Light, dark, or follow Windows", Symbol.Font, () => { Navigate("theme"); return Task.CompletedTask; }));
        panel.Children.Add(SettingsLink("Signatures", "Appearance profiles, images and placement", Symbol.Edit, () => { Navigate("signature-home"); return Task.CompletedTask; }));
        panel.Children.Add(SettingsLink("Certificates", "Signing permissions and token maintenance", Symbol.Contact, () => { Navigate("certificates"); return Task.CompletedTask; }));
        panel.Children.Add(SettingsLink("Tray icon", "Colors for stopped, running and recognized token states", Symbol.View, () => { Navigate("tray"); return Task.CompletedTask; }));
        panel.Children.Add(SettingsLink("Diagnostics", "Build, installation and local service information", Symbol.Setting, () => { Navigate("diagnostics"); return Task.CompletedTask; }));
        panel.Children.Add(SettingsLink("Updates", "Check for a newer version", Symbol.Download, () => CheckForUpdatesAsync(manual: true)));
        return Scroll(panel);
    }

    private UIElement SignatureHomePage()
    {
        var panel = Stack();
        panel.Children.Add(Breadcrumbs(("App configuration", "app"), ("Signatures", "signature-home")));
        panel.Children.Add(SettingsLink("Profiles", "Create and edit reusable signature appearances", Symbol.Document, () => { Navigate("profiles"); return Task.CompletedTask; }));
        return Scroll(panel);
    }

    private UIElement ProfileListPage()
    {
        var panel = Stack();
        panel.Children.Add(Breadcrumbs(("App configuration", "app"), ("Signatures", "signature-home"), ("Profiles", "profiles")));
        panel.Children.Add(Button(AppText.Text("New profile"), () => { viewModel.NewSignatureProfile(); Navigate("signature"); return Task.CompletedTask; }));
        foreach (var profile in viewModel.AppearanceProfiles)
            panel.Children.Add(SettingsLink(profile.Name, profile.IsActive ? "Default for new signing requests" : "Saved signature appearance", Symbol.Document,
                () => { viewModel.SelectedAppearanceProfile = profile; Navigate("signature"); return Task.CompletedTask; }, translateTitle: false));
        return Scroll(panel);
    }

    private UIElement TrayPage()
    {
        var panel = Stack();
        panel.Children.Add(Breadcrumbs(("App configuration", "app"), ("Tray icon", "tray")));
        panel.Children.Add(Text(AppText.Text("Change the status colors. The icon shape and the amber attention state stay the same.")));
        panel.Children.Add(TrayColorEditor("Stopped", nameof(viewModel.TrayStoppedColor), () => viewModel.TrayStoppedColor));
        panel.Children.Add(TrayColorEditor("Running", nameof(viewModel.TrayRunningColor), () => viewModel.TrayRunningColor));
        panel.Children.Add(TrayColorEditor("Token recognized", nameof(viewModel.TrayTokenColor), () => viewModel.TrayTokenColor));
        panel.Children.Add(Button(AppText.Text("Save tray colors"), viewModel.SaveTraySettingsAsync));
        return Scroll(panel);
    }

    private UIElement SignaturePage()
    {
        var layout = new Grid { RowSpacing = 16 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(Breadcrumbs(("App configuration", "app", true), ("Signatures", "signature-home", true), ("Profiles", "profiles", true),
            (viewModel.SelectedAppearanceProfile?.Name ?? AppText.Text("New profile"), "signature", false)));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        actions.Children.Add(Button(AppText.Text("Save profile"), async () => { await viewModel.SaveSignatureAsync(); if (viewModel.Error.Length == 0) Navigate("signature"); }));
        var useDefault = Button(AppText.Text("Use as default"), viewModel.SetDefaultSignatureProfileAsync);
        Bind(useDefault, Control.IsEnabledProperty, nameof(viewModel.CanSetDefaultProfile), BindingMode.OneWay);
        ToolTipService.SetToolTip(useDefault, AppText.Text("Use the saved profile for new requests. Unsaved edits are not applied.")); actions.Children.Add(useDefault);
        actions.Children.Add(Button(AppText.Text("Delete profile…"), async () => { await DeleteSignatureProfileAsync(); if (viewModel.Error.Length == 0) Navigate("profiles"); }));
        Grid.SetRow(actions, 1); layout.Children.Add(actions);
        var work = TwoColumns(); var controls = Stack();
        controls.Children.Add(Edit(AppText.Text("Profile name"), nameof(viewModel.AppearanceProfileName)));
        controls.Children.Add(InlineToggle("Visible signature", nameof(viewModel.StampEnabled), "Draw a graphical stamp in the PDF. The cryptographic signature is always applied."));
        controls.Children.Add(InlineToggle("Signer name", nameof(viewModel.ShowSignerName), "Include the name from the selected signing certificate."));
        controls.Children.Add(InlineToggle("Date and time", nameof(viewModel.ShowDate), "Include signing time in the graphical stamp."));
        controls.Children.Add(InlineToggle("Certificate issuer", nameof(viewModel.ShowIssuer), "Include the certificate authority's name in the stamp."));
        var imageActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        imageActions.Children.Add(Button(AppText.Text("Choose PNG/JPEG…"), ChooseLogoAsync));
        var removeImage = IconButton(Symbol.Delete, "Remove profile image", () => { viewModel.LogoPath = ""; return Task.CompletedTask; });
        Bind(removeImage, Control.IsEnabledProperty, nameof(viewModel.HasSignatureImage), BindingMode.OneWay); imageActions.Children.Add(removeImage);
        controls.Children.Add(imageActions);
        var imageName = Text(""); Bind(imageName, TextBlock.TextProperty, nameof(viewModel.SignatureImageName), BindingMode.OneWay); controls.Children.Add(imageName);
        ToolTipService.SetToolTip(imageName, AppText.Text("Images are stored inside this profile's database when you save. Removing or replacing an image updates that profile only."));
        var imagePosition = new ComboBox { Header = AppText.Text("Image position"), ItemsSource = new[] { "Left", "Right", "Top", "Bottom" }
            .Select(value => new ThemeChoice(value, AppText.Text(value))).ToArray(), DisplayMemberPath = nameof(ThemeChoice.Label),
            SelectedValuePath = nameof(ThemeChoice.Value), HorizontalAlignment = HorizontalAlignment.Stretch };
        Bind(imagePosition, ComboBox.SelectedValueProperty, nameof(viewModel.ImagePosition)); controls.Children.Add(imagePosition);
        var lettering = Stack();
        lettering.Children.Add(SignatureTextFieldsEditor());
        lettering.Children.Add(InlineToggle("Stamp border", nameof(viewModel.ShowStampBorder), "Draw the outer border around the complete graphical signature."));
        var font = new ComboBox { Header = AppText.Text("Font"), ItemsSource = new[] { viewModel.SignatureFontFamily }, HorizontalAlignment = HorizontalAlignment.Stretch };
        font.SelectedItem = viewModel.SignatureFontFamily;
        font.SelectionChanged += (_, _) =>
        {
            if (font.SelectedItem is string family && family != viewModel.SignatureFontFamily && !viewModel.TrySetSignatureFont(family))
                font.SelectedItem = viewModel.SignatureFontFamily;
        };
        lettering.Children.Add(font);
        _ = LoadSignatureFontsAsync(font);
        controls.Children.Add(new Expander { Header = AppText.Text("Text and border"), Content = lettering, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        var dimensions = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        dimensions.ColumnDefinitions.Add(new ColumnDefinition()); dimensions.ColumnDefinitions.Add(new ColumnDefinition());
        var fields = new[] { Number(AppText.Text("Maximum font size (pt)"), nameof(viewModel.FontSize), 5, 22), Number(AppText.Text("Page (-1 = last)"), nameof(viewModel.DefaultPage), -1, 100000),
            Number(AppText.Text("Left (% of page width)"), nameof(viewModel.LeftPercent), 0, 100), Number(AppText.Text("Top (% of page height)"), nameof(viewModel.TopPercent), 0, 100),
            Number(AppText.Text("Width (mm)"), nameof(viewModel.WidthMillimetres), 1, 2000), Number(AppText.Text("Height (mm)"), nameof(viewModel.HeightMillimetres), 1, 2000) };
        for (int i = 0; i < fields.Length; i++)
        {
            if (i % 2 == 0) dimensions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(fields[i], i / 2); Grid.SetColumn(fields[i], i % 2); dimensions.Children.Add(fields[i]);
        }
        controls.Children.Add(new Expander { Header = AppText.Text("Size and position"), Content = dimensions, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        ToolTipService.SetToolTip(dimensions, AppText.Text("Width and height are physical millimetres. Left and top are distances from the page edges as percentages. Text shrinks only when needed to fit the stamp. Legacy percentage-sized profiles keep their existing behavior until you edit their size."));
        controls.Children.Add(ColorEditor(AppText.Text("Text"), nameof(viewModel.TextColor))); controls.Children.Add(ColorEditor(AppText.Text("Background"), nameof(viewModel.BackgroundColor))); controls.Children.Add(ColorEditor(AppText.Text("Border"), nameof(viewModel.BorderColor)));
        work.Children.Add(Scroll(controls)); AddPreview(work); Grid.SetRow(work, 2); layout.Children.Add(work); return layout;
    }

    private UIElement InlineToggle(string label, string path, string explanation)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string shownLabel = AppText.Text(label);
        var text = Text(shownLabel); text.VerticalAlignment = VerticalAlignment.Center; ToolTipService.SetToolTip(text, AppText.Text(explanation)); grid.Children.Add(text);
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 46 };
        Bind(toggle, ToggleSwitch.IsOnProperty, path); ToolTipService.SetToolTip(toggle, AppText.Text(explanation));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, shownLabel);
        Grid.SetColumn(toggle, 1); grid.Children.Add(toggle); return grid;
    }

    private Button IconButton(Symbol symbol, string label, Func<Task> action, string? tooltip = null)
    {
        var button = Button("", action); button.Content = new FontIcon { Glyph = char.ConvertFromUtf32((int)symbol), FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16 };
        button.Padding = new Thickness(6); button.Width = button.Height = 34;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, AppText.Text(label)); ToolTipService.SetToolTip(button, AppText.Text(tooltip ?? label));
        return button;
    }

    private static Button InfoButton(string label, string detail)
    {
        var button = new Button { Content = new FontIcon { Glyph = "\uE946", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 16 }, Padding = new Thickness(6), Width = 34, Height = 34, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, AppText.Text(label)); ToolTipService.SetToolTip(button, AppText.Text(detail));
        button.Flyout = new Flyout { Content = new TextBlock { Text = AppText.Text(detail), TextWrapping = TextWrapping.Wrap, MaxWidth = 420, IsTextSelectionEnabled = true } };
        return button;
    }
}
