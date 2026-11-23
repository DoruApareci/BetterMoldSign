using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private UIElement Breadcrumbs(params (string Label, string Route)[] steps)
    {
        parentRoute = steps.Length > 1 ? steps[^2].Route : null;
        var bar = new BreadcrumbBar { ItemsSource = steps.Select(step => step.Label).ToArray(), FontSize = 23 };
        bar.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><TextBlock Text='{Binding}' FontSize='24' FontWeight='SemiBold' TextTrimming='CharacterEllipsis' /></DataTemplate>");
        bar.ItemClicked += (_, args) => { if (args.Index >= 0 && args.Index < steps.Length - 1) Navigate(steps[args.Index].Route); };
        return bar;
    }

    private Button SettingsLink(string title, string description, Symbol symbol, Func<Task> action)
    {
        var content = new Grid { ColumnSpacing = 18, Padding = new Thickness(8) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(new SymbolIcon(symbol) { VerticalAlignment = VerticalAlignment.Center });
        var labels = new StackPanel { Spacing = 4 };
        labels.Children.Add(new TextBlock { Text = title, FontSize = 17 });
        labels.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Opacity = 0.72 });
        Grid.SetColumn(labels, 1); content.Children.Add(labels);
        var arrow = new FontIcon { Glyph = "\uE76C", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 2); content.Children.Add(arrow);
        var button = Button(title, action); button.Content = content;
        button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, title);
        return button;
    }

    private UIElement AppConfigurationPage()
    {
        var panel = Stack(); panel.Children.Add(Heading("App configuration"));
        panel.Children.Add(SettingsLink("Appearance", "Light, dark, or follow Windows", Symbol.Font, () => { Navigate("theme"); return Task.CompletedTask; }));
        panel.Children.Add(SettingsLink("Signatures", "Appearance profiles, images and placement", Symbol.Edit, () => { Navigate("signature-home"); return Task.CompletedTask; }));
        panel.Children.Add(SettingsLink("Certificates", "Signing permissions and token maintenance", Symbol.Contact, () => { Navigate("certificates"); return Task.CompletedTask; }));
        panel.Children.Add(SettingsLink("Tray icon", "Colors for stopped, running and recognized token states", Symbol.View, () => { Navigate("tray"); return Task.CompletedTask; }));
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
        panel.Children.Add(Button("New profile", () => { viewModel.NewSignatureProfile(); Navigate("signature"); return Task.CompletedTask; }));
        foreach (var profile in viewModel.AppearanceProfiles)
            panel.Children.Add(SettingsLink(profile.Name, profile.IsActive ? "Default for new signing requests" : "Saved signature appearance", Symbol.Document,
                () => { viewModel.SelectedAppearanceProfile = profile; Navigate("signature"); return Task.CompletedTask; }));
        return Scroll(panel);
    }

    private UIElement TrayPage()
    {
        var panel = Stack();
        panel.Children.Add(Breadcrumbs(("App configuration", "app"), ("Tray icon", "tray")));
        panel.Children.Add(Text("Change the status colors. The icon shape and the amber attention state stay the same."));
        panel.Children.Add(TrayColorEditor("Stopped", nameof(viewModel.TrayStoppedColor), () => viewModel.TrayStoppedColor));
        panel.Children.Add(TrayColorEditor("Running", nameof(viewModel.TrayRunningColor), () => viewModel.TrayRunningColor));
        panel.Children.Add(TrayColorEditor("Token recognized", nameof(viewModel.TrayTokenColor), () => viewModel.TrayTokenColor));
        panel.Children.Add(Button("Save tray colors", viewModel.SaveTraySettingsAsync));
        return Scroll(panel);
    }

    private UIElement SignaturePage()
    {
        var layout = new Grid { RowSpacing = 16 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(Breadcrumbs(("App configuration", "app"), ("Signatures", "signature-home"), ("Profiles", "profiles"),
            (viewModel.SelectedAppearanceProfile?.Name ?? "New profile", "signature")));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        actions.Children.Add(Button("Save profile", async () => { await viewModel.SaveSignatureAsync(); if (viewModel.Error.Length == 0) Navigate("signature"); }));
        var useDefault = Button("Use as default", viewModel.SetDefaultSignatureProfileAsync);
        Bind(useDefault, Control.IsEnabledProperty, nameof(viewModel.CanSetDefaultProfile), BindingMode.OneWay);
        ToolTipService.SetToolTip(useDefault, "Use the saved profile for new requests. Unsaved edits are not applied."); actions.Children.Add(useDefault);
        actions.Children.Add(Button("Delete profile…", async () => { await DeleteSignatureProfileAsync(); if (viewModel.Error.Length == 0) Navigate("profiles"); }));
        Grid.SetRow(actions, 1); layout.Children.Add(actions);
        var work = TwoColumns(); var controls = Stack();
        controls.Children.Add(Edit("Profile name", nameof(viewModel.AppearanceProfileName)));
        controls.Children.Add(InlineToggle("Visible signature", nameof(viewModel.StampEnabled), "Draw a graphical stamp in the PDF. The cryptographic signature is always applied."));
        controls.Children.Add(InlineToggle("Signer name", nameof(viewModel.ShowSignerName), "Include the name from the selected signing certificate."));
        controls.Children.Add(InlineToggle("Date and time", nameof(viewModel.ShowDate), "Include signing time in the graphical stamp."));
        controls.Children.Add(InlineToggle("Certificate issuer", nameof(viewModel.ShowIssuer), "Include the certificate authority's name in the stamp."));
        var imageActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        imageActions.Children.Add(Button("Choose PNG/JPEG…", ChooseLogoAsync));
        var removeImage = IconButton(Symbol.Delete, "Remove profile image", () => { viewModel.LogoPath = ""; return Task.CompletedTask; });
        Bind(removeImage, Control.IsEnabledProperty, nameof(viewModel.HasSignatureImage), BindingMode.OneWay); imageActions.Children.Add(removeImage);
        controls.Children.Add(imageActions);
        var imageName = Text(""); Bind(imageName, TextBlock.TextProperty, nameof(viewModel.SignatureImageName), BindingMode.OneWay); controls.Children.Add(imageName);
        ToolTipService.SetToolTip(imageName, "Images are stored inside this profile's database when you save. Removing or replacing an image updates that profile only.");
        var imagePosition = new ComboBox { Header = "Image position", ItemsSource = new[] { "Left", "Right", "Top", "Bottom" }, HorizontalAlignment = HorizontalAlignment.Stretch };
        Bind(imagePosition, ComboBox.SelectedItemProperty, nameof(viewModel.ImagePosition)); controls.Children.Add(imagePosition);
        var lettering = Stack();
        lettering.Children.Add(SignatureTextFieldsEditor());
        lettering.Children.Add(InlineToggle("Stamp border", nameof(viewModel.ShowStampBorder), "Draw the outer border around the complete graphical signature."));
        var font = new ComboBox { Header = "Font", ItemsSource = new[] { viewModel.SignatureFontFamily }, HorizontalAlignment = HorizontalAlignment.Stretch };
        font.SelectedItem = viewModel.SignatureFontFamily;
        font.SelectionChanged += (_, _) =>
        {
            if (font.SelectedItem is string family && family != viewModel.SignatureFontFamily && !viewModel.TrySetSignatureFont(family))
                font.SelectedItem = viewModel.SignatureFontFamily;
        };
        lettering.Children.Add(font);
        _ = LoadSignatureFontsAsync(font);
        controls.Children.Add(new Expander { Header = "Text and border", Content = lettering, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        var dimensions = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        dimensions.ColumnDefinitions.Add(new ColumnDefinition()); dimensions.ColumnDefinitions.Add(new ColumnDefinition());
        var fields = new[] { Number("Maximum font size (pt)", nameof(viewModel.FontSize), 5, 22), Number("Page (-1 = last)", nameof(viewModel.DefaultPage), -1, 100000),
            Number("Left (% of page width)", nameof(viewModel.LeftPercent), 0, 100), Number("Top (% of page height)", nameof(viewModel.TopPercent), 0, 100),
            Number("Width (mm)", nameof(viewModel.WidthMillimetres), 1, 2000), Number("Height (mm)", nameof(viewModel.HeightMillimetres), 1, 2000) };
        for (int i = 0; i < fields.Length; i++)
        {
            if (i % 2 == 0) dimensions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(fields[i], i / 2); Grid.SetColumn(fields[i], i % 2); dimensions.Children.Add(fields[i]);
        }
        controls.Children.Add(new Expander { Header = "Size and position", Content = dimensions, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        ToolTipService.SetToolTip(dimensions, "Width and height are physical millimetres. Left and top are distances from the page edges as percentages. Text shrinks only when needed to fit the stamp. Legacy percentage-sized profiles keep their existing behavior until you edit their size.");
        controls.Children.Add(ColorEditor("Text", nameof(viewModel.TextColor))); controls.Children.Add(ColorEditor("Background", nameof(viewModel.BackgroundColor))); controls.Children.Add(ColorEditor("Border", nameof(viewModel.BorderColor)));
        work.Children.Add(Scroll(controls)); AddPreview(work); Grid.SetRow(work, 2); layout.Children.Add(work); return layout;
    }

    private UIElement InlineToggle(string label, string path, string explanation)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = Text(label); text.VerticalAlignment = VerticalAlignment.Center; ToolTipService.SetToolTip(text, explanation); grid.Children.Add(text);
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 46 };
        Bind(toggle, ToggleSwitch.IsOnProperty, path); ToolTipService.SetToolTip(toggle, explanation);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, label);
        Grid.SetColumn(toggle, 1); grid.Children.Add(toggle); return grid;
    }

    private UIElement CertificatePage()
    {
        var layout = new Grid { RowSpacing = 14 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(Breadcrumbs(("App configuration", "app"), ("Certificates", "certificates")));
        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var search = new TextBox { PlaceholderText = "Search by name, issuer, SHA-1 or SHA-256", Text = certificateSearch };
        var results = Stack();
        search.TextChanged += (_, _) => { certificateSearch = search.Text; FillCertificateRows(results); };
        toolbar.Children.Add(search);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        actions.Children.Add(IconButton(Symbol.Refresh, "Refresh certificates", async () => { await viewModel.RefreshAsync(); if (currentModule == "certificates") page.Content = CertificatePage(); }));
        actions.Children.Add(InfoButton("Certificate use", "Use for signing controls visibility and permission. Off hides the certificate from signing lists and blocks its use. Save to apply. This does not remove it from Windows or your token."));
        actions.Children.Add(IconButton(Symbol.Save, "Save certificate preferences", viewModel.SaveCertificatesAsync));
        Grid.SetColumn(actions, 1); toolbar.Children.Add(actions);
        Grid.SetRow(toolbar, 1); layout.Children.Add(toolbar);
        FillCertificateRows(results); var list = Scroll(results); Grid.SetRow(list, 2); layout.Children.Add(list);
        return layout;
    }

    private void FillCertificateRows(StackPanel results)
    {
        results.Children.Clear();
        foreach (var item in viewModel.Certificates.DistinctBy(value => value.Sha256).Where(value => value.MatchesSearch(certificateSearch)))
        {
            var matches = viewModel.Certificates.Where(value => value.Sha256 == item.Sha256).ToArray();
            var header = new Grid { ColumnSpacing = 12 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var names = new StackPanel { Spacing = 3, MinHeight = 42, VerticalAlignment = VerticalAlignment.Center };
            var title = new Grid { ColumnSpacing = 10 };
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock { Text = item.HeaderName, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(name, item.SubjectName); title.Children.Add(name);
            var provider = new TextBlock { Text = item.HeaderProvider, FontSize = 12, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(provider, 1); title.Children.Add(provider); names.Children.Add(title);
            if (item.HeaderIssuer.Length > 0) names.Children.Add(new TextBlock { Text = item.HeaderIssuer, FontSize = 13, Opacity = 0.72, TextTrimming = TextTrimming.CharacterEllipsis });
            header.Children.Add(names);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var token = matches.FirstOrDefault(value => value.CanChangePin);
            if (token is not null) actions.Children.Add(IconButton(Symbol.Permissions, "Change token PIN", () => viewModel.ChangeTokenPinAsync(token)));
            else if (matches.FirstOrDefault(value => value.IsIndependentToken) is { } independent
                && File.Exists(Path.Combine(AppContext.BaseDirectory, "server", "pin-admin-x86", "middleware", "eps2003csp11.dll")))
                actions.Children.Add(IconButton(Symbol.Permissions, "Change token PIN", () => viewModel.ChangeTokenPinWithMiddlewareAsync(independent)));
            var enabled = new ToggleSwitch { IsOn = item.UseForSigning, OnContent = "", OffContent = "", MinWidth = 46 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(enabled, "Use for signing: " + item.SubjectName);
            ToolTipService.SetToolTip(enabled, "Allow this certificate for signing. Off hides and blocks it. Save preferences to apply.");
            enabled.Toggled += (_, _) => item.UseForSigning = enabled.IsOn;
            var installed = matches.FirstOrDefault(value => value.CanDeleteFromWindows);
            if (installed is not null)
                actions.Children.Add(IconButton(Symbol.Delete, "Remove certificate from Windows", () => DeleteCertificateAsync(installed),
                    "Remove this certificate from Windows Personal certificates. Private keys and the USB-token certificate are kept. Confirmation is required."));
            actions.Children.Add(InfoButton("Certificate information", item.MpassCompatibility + "\n\nUse for signing is applied only after Save. Expand this entry for fingerprints and provider details."));
            actions.Children.Add(enabled);
            Grid.SetColumn(actions, 1); header.Children.Add(actions);
            var details = Stack();
            details.Children.Add(Text(string.Join(", ", matches.Select(value => value.Provider).Distinct()) + " • key " + item.KeyStatus + " • trust " + item.TrustStatus));
            details.Children.Add(Text(item.DisplayName));
            var hashes = Text("SHA-256: " + item.Sha256 + "\nSHA-1: " + item.Sha1); hashes.IsTextSelectionEnabled = true; details.Children.Add(hashes);
            details.Children.Add(Text("Subject: " + item.Certificate.SubjectDN + "\nIssuer: " + item.Certificate.IssuerDN));
            var expander = new Expander { Header = header, Content = details, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            expander.SizeChanged += (_, args) => header.Width = Math.Max(160, args.NewSize.Width - 108);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(expander, item.SubjectName + ", " + item.IssuerName);
            results.Children.Add(expander);
        }
        if (results.Children.Count == 0) results.Children.Add(Text("No certificates match your search."));
    }

    private Button IconButton(Symbol symbol, string label, Func<Task> action, string? tooltip = null)
    {
        var button = Button("", action); button.Content = new FontIcon { Glyph = char.ConvertFromUtf32((int)symbol), FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16 };
        button.Padding = new Thickness(6); button.Width = button.Height = 34;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label); ToolTipService.SetToolTip(button, tooltip ?? label);
        return button;
    }

    private static Button InfoButton(string label, string detail)
    {
        var button = new Button { Content = new FontIcon { Glyph = "\uE946", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 16 }, Padding = new Thickness(6), Width = 34, Height = 34, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label); ToolTipService.SetToolTip(button, detail);
        button.Flyout = new Flyout { Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, IsTextSelectionEnabled = true } };
        return button;
    }
}
