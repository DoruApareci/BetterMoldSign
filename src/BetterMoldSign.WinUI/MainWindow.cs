using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Core = BetterMoldSign.Core;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel viewModel = new();
    private readonly Grid root = (Grid)Microsoft.UI.Xaml.Markup.XamlReader.Load("<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource ApplicationPageBackgroundThemeBrush}' />");
    private readonly ThemeSettings? titleBarThemeSettings;
    private readonly ContentControl page = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly NavigationView navigation = new() { IsSettingsVisible = false, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, PaneDisplayMode = NavigationViewPaneDisplayMode.Left, OpenPaneLength = 240, AlwaysShowHeader = false };
    private readonly InfoBar error = new() { Severity = InfoBarSeverity.Error, IsClosable = true };
    private readonly InfoBar trust = new() { Severity = InfoBarSeverity.Informational, IsClosable = false, Title = "Browser integration" };
    private readonly Canvas pageCanvas = new() { Width = 600, Background = Brush("#FFFFFF") };
    private readonly Image documentImage = new() { Width = 600, Stretch = Stretch.Fill };
    private readonly Border stamp = new() { BorderThickness = new Thickness(1), Padding = new Thickness(7), CanDrag = false };
    private readonly Image stampLogo = new() { Stretch = Stretch.Uniform, MaxWidth = 100, MaxHeight = 90, Margin = new Thickness(0, 0, 8, 0) };
    private readonly StackPanel stampLettering = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Viewbox stampLetteringHost = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
    private string? displayedLogoPosition;
    private readonly TextBlock pageLabel = new();
    private readonly ScrollViewer preview = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, ZoomMode = ZoomMode.Enabled, MinZoomFactor = 0.5f, MaxZoomFactor = 5f, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly SemaphoreSlim previewGate = new(1, 1);
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private readonly TrayIcon tray;
    private PdfPreview? pdf;
    private int pageIndex;
    private double pageWidth = 595;
    private double pageHeight = 842;
    private Windows.Foundation.Point? drag;
    private bool exiting;
    private int previewGeneration;
    private string currentModule = "documents";
    private string? parentRoute;
    private string? displayedLogo;
    private string documentMode = "choose";
    private string certificateSearch = "";
    private readonly List<DocumentChoice> documentChoices = [];
    private Task? initialization;

    public MainWindow()
    {
        Title = "BetterMoldSign";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "BetterMoldSign.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1320, 900));
        var body = new Grid { Padding = new Thickness(24), RowSpacing = 14 };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(error); Grid.SetRow(trust, 1); body.Children.Add(trust); Grid.SetRow(page, 2); body.Children.Add(page);
        trust.ActionButton = Button("Review certificate", ReviewTrustAsync);
        navigation.Content = body;
        navigation.MenuItems.Add(Nav("Sign & verify", "documents", Symbol.Document));
        navigation.MenuItems.Add(Nav("Server", "server", Symbol.World));
        navigation.MenuItems.Add(Nav("App configuration", "app", Symbol.Setting));
        navigation.SelectionChanged += (_, e) =>
        {
            try { Navigate((e.SelectedItem as NavigationViewItem)?.Tag?.ToString() ?? "documents"); }
            catch (Exception failure)
            {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(viewModel.DatabasePath)!, "startup-error.log"), failure.ToString());
                error.Message = "Navigation: " + failure.Message; error.IsOpen = true;
            }
        };
        navigation.ItemInvoked += (_, e) =>
        {
            if (e.InvokedItemContainer is NavigationViewItem { Tag: "app" }) Navigate("app");
        };
        root.Children.Add(navigation);
        Content = root;
        root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, args) =>
        {
            if (args.GetCurrentPoint(root).Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.XButton1Released
                && parentRoute is { } parent)
            {
                Navigate(parent);
                args.Handled = true;
            }
        }), handledEventsToo: true);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var titleBar = new TitleBar
            {
                Title = Title,
                IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "BetterMoldSign.png"))) }
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.Children.Add(titleBar);
            Grid.SetRow(navigation, 1);
            navigation.IsTitleBarAutoPaddingEnabled = false;
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(titleBar);

            titleBarThemeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
            titleBarThemeSettings.Changed += (_, _) => DispatcherQueue.TryEnqueue(ApplyTitleBarTheme);
            root.ActualThemeChanged += (_, _) => ApplyTitleBarTheme();
        }
        var stampContent = new Grid();
        stampLetteringHost.Child = stampLettering;
        stampContent.Children.Add(stampLogo); stampContent.Children.Add(stampLetteringHost); stamp.Child = stampContent;
        pageCanvas.Children.Add(documentImage); pageCanvas.Children.Add(stamp); preview.Content = pageCanvas;
        preview.SizeChanged += (_, _) => { if (pdf is not null) DispatcherQueue.TryEnqueue(FitPreview); };
        ConfigurePreviewPanning();
        stamp.PointerPressed += StampPressed; stamp.PointerMoved += StampMoved; stamp.PointerReleased += StampReleased; stamp.PointerCaptureLost += (_, _) => drag = null;
        viewModel.PropertyChanged += ViewModelChanged;
        tray = new TrayIcon(this, viewModel);
        AppWindow.Closing += (_, e) => { if (!exiting) { e.Cancel = true; AppWindow.Hide(); } };
        timer = DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromSeconds(10);
        Closed += (_, _) => { updateLifetime.Cancel(); timer.Stop(); tray.Dispose(); viewModel.PropertyChanged -= ViewModelChanged; pdf?.Dispose(); pdf = null; viewModel.Dispose(); };
        timer.Tick += async (_, _) => { if (!viewModel.IsBusy) await viewModel.RefreshAsync(liveOnly: true); };
        root.Loaded += async (_, _) => await InitializeAsync();
    }

    internal Task InitializeAsync() => initialization ??= InitializeCoreAsync();
    private async Task InitializeCoreAsync()
    {
        navigation.SelectedItem = navigation.MenuItems[0];
        ApplyTheme();
        await viewModel.InitializeAsync();
        UpdateStatus();
        timer.Start();
        _ = CheckForUpdatesAsync();
    }

    internal void ShowWindow() { AppWindow.Show(); Activate(); }
    internal async void ExitDesktop()
    {
        if (viewModel.IsBusy) return;
        await previewGate.WaitAsync();
        try { exiting = true; ++previewGeneration; Close(); }
        finally { previewGate.Release(); }
    }

    private static NavigationViewItem Nav(string title, string tag, Symbol icon) => new() { Content = title, Tag = tag, Icon = new SymbolIcon(icon) };
    private void Navigate(string module)
    {
        currentModule = module;
        parentRoute = null;
        if (preview.Parent is Panel parent) parent.Children.Remove(preview);
        if (pageLabel.Parent is Panel labelParent) labelParent.Children.Remove(pageLabel);
        page.Content = currentModule switch { "server" => ServerPage(), "app" => AppConfigurationPage(), "theme" => ThemePage(), "tray" => TrayPage(), "signature-home" => SignatureHomePage(), "profiles" => ProfileListPage(), "signature" => SignaturePage(), "certificates" => CertificatePage(), _ => DocumentPage() };
        if (currentModule == "signature" || currentModule == "documents" && documentMode == "verify") _ = LoadPreviewAsync();
    }

    private UIElement DocumentPage()
    {
        var layout = new Grid { RowSpacing = 20 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = Stack(); header.Children.Add(Heading("Sign & verify"));
        var selection = Stack(); selection.Children.Add(new SymbolIcon(Symbol.OpenFile) { HorizontalAlignment = HorizontalAlignment.Center });
        selection.Children.Add(new TextBlock { Text = "Choose or drop PDF files here", FontSize = 19, HorizontalAlignment = HorizontalAlignment.Center });
        selection.Children.Add(new TextBlock { Text = "PDF documents · up to 10 MiB each", HorizontalAlignment = HorizontalAlignment.Center });
        var choose = Button("Choose files…", OpenDocumentAsync); choose.Style = (Style)Application.Current.Resources["AccentButtonStyle"]; choose.HorizontalAlignment = HorizontalAlignment.Center; selection.Children.Add(choose);
        var drop = Card(selection); drop.Padding = new Thickness(24); drop.AllowDrop = true;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(drop, "Drop PDF documents here");
        drop.DragOver += (_, e) => e.AcceptedOperation = !viewModel.IsBusy && e.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None;
        drop.Drop += async (_, e) =>
        {
            if (viewModel.IsBusy || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            try
            {
                var files = (await e.DataView.GetStorageItemsAsync()).OfType<Windows.Storage.StorageFile>().ToArray();
                await SelectDocumentsAsync(files.Select(file => file.Path));
            }
            catch (Exception failure) { ShowError(failure.Message); }
        };
        header.Children.Add(drop); layout.Children.Add(header);
        if (!viewModel.HasSelectedDocument) return layout;
        var work = documentMode == "verify" ? TwoColumns() : new Grid();
        var tools = Stack();
        var filesList = new ComboBox { Header = "Selected document", ItemsSource = documentChoices, DisplayMemberPath = nameof(DocumentChoice.Name), HorizontalAlignment = HorizontalAlignment.Stretch };
        filesList.SelectedItem = documentChoices.FirstOrDefault(item => item.Path == viewModel.SelectedDocumentPath);
        Bind(filesList, Control.IsEnabledProperty, nameof(viewModel.CanAct), BindingMode.OneWay);
        filesList.SelectionChanged += async (_, _) =>
        {
            if (filesList.SelectedItem is DocumentChoice file && file.Path != viewModel.SelectedDocumentPath && !viewModel.IsBusy)
                await LoadDocumentChoiceAsync(file.Path);
        };
        tools.Children.Add(filesList);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        actions.Children.Add(Button("Sign", () => { documentMode = "sign"; RebuildDocumentPage(); return Task.CompletedTask; }));
        actions.Children.Add(Button("Verify", async () => { documentMode = "verify"; RebuildDocumentPage(); await viewModel.VerifyAsync(); await LoadPreviewAsync(); }));
        tools.Children.Add(actions);
        if (documentMode == "sign")
        {
            tools.Children.Add(new TextBlock { Text = "Choose your signature", FontSize = 20 });
            var certificates = new ComboBox { Header = "Signing certificate", ItemsSource = viewModel.SigningCertificates, DisplayMemberPath = nameof(CertificateItem.DisplayName), HorizontalAlignment = HorizontalAlignment.Stretch };
            Bind(certificates, ComboBox.SelectedItemProperty, nameof(viewModel.SelectedCertificate)); Bind(certificates, Control.IsEnabledProperty, nameof(viewModel.CanAct), BindingMode.OneWay); tools.Children.Add(certificates);
            tools.Children.Add(ProfilePicker());
            if (viewModel.SigningCertificates.Count == 0) tools.Children.Add(Text("No enabled signing certificate. Refresh or enable one in App configuration → Certificates."));
            tools.Children.Add(Button("Refresh certificates", () => viewModel.RefreshAsync()));
            tools.Children.Add(Button("Continue to review and sign", SignAsync));
            tools.Children.Add(Text("Review the page and signature position in the approval window. Choose a save location after signing."));
        }
        if (documentMode == "verify")
        {
            tools.Children.Add(new TextBlock { Text = "Signature verification", FontSize = 20 });
            tools.Children.Add(BoundText(nameof(viewModel.Verification)));
            AddPreview(work);
        }
        if (viewModel.HasSignedDocument)
        {
            tools.Children.Add(Text("Your signed PDF is ready."));
            tools.Children.Add(Button("Save signed PDF…", SaveSignedDocumentAsync));
        }
        tools.Children.Add(BoundText(nameof(viewModel.Status)));
        work.Children.Add(Scroll(tools)); Grid.SetRow(work, 1); layout.Children.Add(work); return layout;
    }

    private void RebuildDocumentPage()
    {
        if (preview.Parent is Panel parent) parent.Children.Remove(preview);
        if (pageLabel.Parent is Panel labelParent) labelParent.Children.Remove(pageLabel);
        page.Content = DocumentPage();
        UpdateStamp();
    }

    private UIElement ServerPage()
    {
        var panel = Stack(); panel.Children.Add(Heading("Local signing server"));
        var toggle = new ToggleSwitch { Header = "Enable server", OnContent = "Running", OffContent = "Stopped" };
        Bind(toggle, ToggleSwitch.IsOnProperty, nameof(viewModel.IsServerEnabled), BindingMode.OneWay);
        Bind(toggle, Control.IsEnabledProperty, nameof(viewModel.CanAct), BindingMode.OneWay);
        toggle.Toggled += async (_, _) => { if (toggle.IsOn != viewModel.IsServerEnabled) await viewModel.SetServerEnabledAsync(toggle.IsOn); };
        panel.Children.Add(toggle); panel.Children.Add(BoundText(nameof(viewModel.Status))); panel.Children.Add(BoundText(nameof(viewModel.Endpoint)));
        panel.Children.Add(Toggle("Start server when this app opens", nameof(viewModel.StartServerOnAppLaunch)));
        var advanced = Stack();
        var ports = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        var http = Number("HTTP port", nameof(viewModel.HttpPort), 0, 65535); http.Width = 160; ports.Children.Add(http);
        var https = Number("HTTPS port", nameof(viewModel.HttpsPort), 0, 65535); https.Width = 160; ports.Children.Add(https); advanced.Children.Add(ports);
        advanced.Children.Add(Edit("TLS certificate PFX", nameof(viewModel.TlsCertificatePath)));
        advanced.Children.Add(Edit("Timestamp service URL", nameof(viewModel.TimestampUrl)));
        advanced.Children.Add(Edit("Allowed websites (exact HTTPS origins)", nameof(viewModel.AllowedOriginsText), multiline: true));
        advanced.Children.Add(Help("Signing providers", "Windows CSP/CNG certificates and supported STISC USB tokens are discovered automatically. Add a provider-installed PKCS#11 module only if its certificate is unavailable through Windows or the independent provider."));
        advanced.Children.Add(Edit("Optional middleware modules (one absolute path per line)", nameof(viewModel.Pkcs11Modules), multiline: true));
        panel.Children.Add(new Expander { Header = "Advanced settings", Content = advanced, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        panel.Children.Add(Button("Save server settings", viewModel.SaveServerAsync));
        panel.Children.Add(Button("Refresh installed certificates", () => viewModel.RefreshAsync()));
        panel.Children.Add(Help("Provider details", viewModel.ProviderStatus));
        return Scroll(panel);
    }

    private UIElement ThemePage()
    {
        var panel = Stack(); panel.Children.Add(Breadcrumbs(("App configuration", "app"), ("Appearance", "theme")));
        panel.Children.Add(Text("Choose the appearance for the app. System follows Windows, including contrast settings."));
        var theme = new ComboBox { Header = "Appearance", ItemsSource = new[] { "System", "Light", "Dark" }, Width = 260 };
        Bind(theme, ComboBox.SelectedItemProperty, nameof(viewModel.ThemePreference)); panel.Children.Add(theme);
        panel.Children.Add(Button("Save theme", viewModel.SaveThemeAsync));
        panel.Children.Add(Help("Configuration storage", "Settings and all signature profiles share one database:\n" + viewModel.DatabasePath + "\nClose the app and server before transferring it. Private keys, PINs and Windows trust are not transferred."));
        return Scroll(panel);
    }

    private void Bind(DependencyObject target, DependencyProperty property, string path, BindingMode mode = BindingMode.TwoWay) => (target as FrameworkElement)!.SetBinding(property, new Binding { Source = viewModel, Path = new PropertyPath(path), Mode = mode, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
    private TextBlock BoundText(string path) { var text = Text(""); Bind(text, TextBlock.TextProperty, path, BindingMode.OneWay); return text; }
    private TextBox Edit(string label, string path, bool multiline = false) { var box = new TextBox { Header = label, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap }; Bind(box, TextBox.TextProperty, path); return box; }
    private NumberBox Number(string label, string path, double min, double max)
    {
        var box = new NumberBox { Header = label, Minimum = min, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        Bind(box, NumberBox.ValueProperty, path);
        box.Loaded += (_, _) =>
        {
            var input = FindNumberInput(box);
            if (input is null) return;
            input.TextChanged += (_, _) =>
            {
                if (double.TryParse(input.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out double value)
                    && double.IsFinite(value) && value >= min && value <= max && value != box.Value) box.Value = value;
            };
        };
        return box;
    }
    private static TextBox? FindNumberInput(DependencyObject parent)
    {
        if (parent is TextBox input && input.Name == "InputBox") return input;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (FindNumberInput(VisualTreeHelper.GetChild(parent, index)) is { } child) return child;
        return null;
    }
    private ToggleSwitch Toggle(string label, string path) { var toggle = new ToggleSwitch { Header = label }; Bind(toggle, ToggleSwitch.IsOnProperty, path); return toggle; }
    private Button Button(string label, Func<Task> action) { var button = new Button { Content = label }; Bind(button, Control.IsEnabledProperty, nameof(viewModel.CanAct), BindingMode.OneWay); button.Click += async (_, _) => { try { await action(); } catch (Exception failure) { ShowError(failure.Message); } }; return button; }
    private static StackPanel Stack() => new() { Spacing = 12 };
    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 26, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private static ScrollViewer Scroll(UIElement content) => new() { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private static Grid TwoColumns() { var grid = new Grid { ColumnSpacing = 24 }; grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star), MinWidth = 300 }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star), MinWidth = 400 }); return grid; }
    private static Border Card(UIElement content) => new() { Child = content, Padding = new Thickness(16), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(80, 128, 128, 128)), Background = new SolidColorBrush(Color.FromArgb(8, 128, 128, 128)), HorizontalAlignment = HorizontalAlignment.Stretch };
    private static UIElement Help(string label, string detail)
    {
        var button = new Button { Content = new FontIcon { Glyph = "\uE946", FontFamily = new FontFamily("Segoe Fluent Icons") }, Padding = new Thickness(6), VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, detail);
        button.Flyout = new Flyout { Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, IsTextSelectionEnabled = true } };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }; panel.Children.Add(button); panel.Children.Add(Text(label)); return panel;
    }
    private ComboBox ProfilePicker()
    {
        var picker = new ComboBox { Header = "Signature appearance profile", ItemsSource = viewModel.AppearanceProfiles, DisplayMemberPath = nameof(Core.SignatureAppearanceProfile.Name), HorizontalAlignment = HorizontalAlignment.Stretch };
        Bind(picker, ComboBox.SelectedItemProperty, nameof(viewModel.SelectedAppearanceProfile)); Bind(picker, Control.IsEnabledProperty, nameof(viewModel.CanAct), BindingMode.OneWay); return picker;
    }
    private void ShowError(string message) { error.Message = message; error.IsOpen = true; }

    private UIElement ColorEditor(string title, string property)
    {
        var expander = new Expander { Header = title + " color", HorizontalAlignment = HorizontalAlignment.Stretch };
        var picker = new ColorPicker { IsAlphaEnabled = false, IsAlphaSliderVisible = false, IsAlphaTextInputVisible = false };
        picker.SetBinding(ColorPicker.ColorProperty, new Binding { Source = viewModel, Path = new PropertyPath(property), Mode = BindingMode.TwoWay, Converter = new ColorValueConverter(), UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        expander.Content = picker; return expander;
    }

    private async Task OpenDocumentAsync()
    {
        var picker = new FileOpenPicker(); picker.FileTypeFilter.Add(".pdf"); InitializePicker(picker);
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count > 0) await SelectDocumentsAsync(files.Select(file => file.Path));
    }
    private async Task SelectDocumentsAsync(IEnumerable<string> paths)
    {
        var selected = paths.Take(101).ToArray();
        if (selected.Length > 100 || selected.Any(path => !Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose up to 100 PDF documents. Each document is signed or verified separately.");
        if (selected.Length == 0) return;
        await viewModel.LoadDocumentAsync(selected[0]);
        if (viewModel.Error.Length != 0) return;
        documentChoices.Clear();
        documentChoices.AddRange(selected.Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new DocumentChoice(path)));
        documentMode = "choose";
        if (currentModule == "documents") RebuildDocumentPage(); else if (currentModule == "signature") await LoadPreviewAsync();
    }
    private async Task LoadDocumentChoiceAsync(string path)
    {
        await viewModel.LoadDocumentAsync(path);
        if (viewModel.Error.Length == 0) { documentMode = "choose"; RebuildDocumentPage(); }
    }
    private async Task ChooseLogoAsync()
    {
        var picker = new FileOpenPicker(); foreach (string type in new[] { ".png", ".jpg", ".jpeg" }) picker.FileTypeFilter.Add(type); InitializePicker(picker);
        var file = await picker.PickSingleFileAsync();
        if (file is not null)
        {
            if (new FileInfo(file.Path).Length is <= 0 or > 2_000_000) throw new ArgumentException("Choose a PNG/JPEG no larger than 2 MB.");
            viewModel.LogoPath = file.Path;
        }
    }
    private async Task SignAsync()
    {
        if (!viewModel.HasSelectedDocument) { error.Message = "Open a PDF first."; error.IsOpen = true; return; }
        await viewModel.SignAsync();
        if (viewModel.Error.Length != 0 || !viewModel.HasSignedDocument) return;
        RebuildDocumentPage();
        await SaveSignedDocumentAsync();
    }
    private async Task SaveSignedDocumentAsync()
    {
        var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(viewModel.DocumentName) + ".signed" }; picker.FileTypeChoices.Add("Signed PDF", new[] { ".pdf" }); InitializePicker(picker);
        var file = await picker.PickSaveFileAsync(); if (file is not null) await viewModel.SaveSignedDocumentAsync(file.Path);
    }
    private async Task DeleteSignatureProfileAsync()
    {
        if (viewModel.SelectedAppearanceProfile is not { } selected) return;
        var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "Delete signature profile?", Content = selected.Name, PrimaryButtonText = "Delete profile", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await viewModel.DeleteSignatureProfileAsync();
    }
    private async Task DeleteCertificateAsync(CertificateItem item)
    {
        await viewModel.DeleteCertificateAsync(item);
        if (viewModel.Error.Length == 0 && currentModule == "certificates") page.Content = CertificatePage();
    }
    private void InitializePicker(object picker) => WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
    private async Task ReviewTrustAsync()
    {
        var certificate = viewModel.InspectPortalCertificate();
        string fingerprint = certificate.Sha256;
        var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "Trust this localhost certificate?", Content = $"Generated locally by BetterMoldSign for localhost.cts.md.\nSource: {certificate.PublicCertificatePath}\nExpires: {certificate.ExpiresUtc:u}\nDestination: CurrentUser / Root\n\nSHA-256: {fingerprint}\n\nApprove only this exact public certificate.", PrimaryButtonText = "Trust reviewed certificate", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) { viewModel.TrustReviewedCertificate(fingerprint); UpdateStatus(); }
    }

    private async Task LoadPreviewAsync()
    {
        int generation = ++previewGeneration;
        await previewGate.WaitAsync();
        try
        {
            if (generation != previewGeneration) return;
            PdfPreview next = await PdfPreview.OpenAsync(viewModel.PreviewBytes());
            if (generation != previewGeneration) { next.Dispose(); return; }
            pdf?.Dispose(); pdf = next; pageIndex = currentModule == "signature" ? viewModel.Appearance.PageNumber < 0 ? pdf.PageCount - 1 : Math.Clamp(viewModel.Appearance.PageNumber - 1, 0, pdf.PageCount - 1) : 0;
            preview.ChangeView(0, 0, 1, disableAnimation: true);
            await RenderPreviewCoreAsync();
        }
        catch (Exception failure) { error.Message = "PDF preview: " + failure.Message; error.IsOpen = true; }
        finally { previewGate.Release(); }
    }
    private async Task TurnPageAsync(int direction)
    {
        if (pdf is null || !await previewGate.WaitAsync(0)) return;
        try { pageIndex = Math.Clamp(pageIndex + direction, 0, pdf.PageCount - 1); await RenderPreviewCoreAsync(); }
        catch (Exception failure) { error.Message = failure.Message; error.IsOpen = true; }
        finally { previewGate.Release(); }
    }
    private async Task RenderPreviewCoreAsync()
    {
        if (pdf is null) return;
        var rendered = await pdf.RenderAsync(pageIndex); pageWidth = rendered.Width; pageHeight = rendered.Height;
        viewModel.SetPreviewPageSize(pageWidth, pageHeight);
        documentImage.Source = rendered.Image; FitPreview();
        pageLabel.Text = $"Page {pageIndex + 1} of {pdf.PageCount}"; UpdateStamp();
    }
    private async Task ShowConfiguredPageAsync()
    {
        await previewGate.WaitAsync();
        try
        {
            if (pdf is null) return;
            int target = viewModel.Appearance.PageNumber < 0 ? pdf.PageCount - 1 : Math.Clamp(viewModel.Appearance.PageNumber - 1, 0, pdf.PageCount - 1);
            if (pageIndex == target) return;
            pageIndex = target;
            await RenderPreviewCoreAsync();
        }
        catch (Exception failure) { error.Message = failure.Message; error.IsOpen = true; }
        finally { previewGate.Release(); }
    }
    private void FitPreview()
    {
        if (preview.ActualWidth <= 24 || preview.ActualHeight <= 24) return;
        double width = Math.Min(preview.ActualWidth - 20, (preview.ActualHeight - 20) * pageWidth / pageHeight);
        pageCanvas.Width = documentImage.Width = Math.Max(80, width);
        pageCanvas.Height = documentImage.Height = pageCanvas.Width * pageHeight / pageWidth;
        UpdateStamp();
    }
    private void UpdateStamp()
    {
        if (pdf is null || !double.IsFinite(pageCanvas.Width) || !double.IsFinite(pageCanvas.Height)
            || pageCanvas.Width <= 0 || pageCanvas.Height <= 0)
        {
            stamp.Visibility = Visibility.Collapsed;
            return;
        }
        Core.PdfSignatureAppearanceOptions appearance;
        try { appearance = viewModel.Appearance.ForPage(pageWidth, pageHeight); }
        catch (ArgumentException failure) { stamp.Visibility = Visibility.Collapsed; error.Message = failure.Message; error.IsOpen = true; return; }
        int targetPage = appearance.PageNumber < 0 ? (pdf?.PageCount ?? 1) - 1 : Math.Clamp(appearance.PageNumber - 1, 0, (pdf?.PageCount ?? 1) - 1);
        stamp.Visibility = currentModule == "signature" && appearance.Enabled && pageIndex == targetPage ? Visibility.Visible : Visibility.Collapsed;
        stamp.Width = appearance.Width * pageCanvas.Width; stamp.Height = appearance.Height * pageCanvas.Height;
        Canvas.SetLeft(stamp, appearance.X * pageCanvas.Width); Canvas.SetTop(stamp, appearance.Y * pageCanvas.Height);
        stamp.Background = Brush(appearance.BackgroundColor); stamp.BorderBrush = Brush(appearance.BorderColor);
        stamp.BorderThickness = new Thickness(appearance.ShowBorder ? 1 : 0);
        double scale = pageCanvas.Width / pageWidth;
        double padding = Math.Max(2, appearance.FontSize * 0.25) * scale;
        stamp.Padding = new Thickness(padding);
        UpdateStampImagePosition(appearance.LogoPosition);
        if (displayedLogo != appearance.LogoImagePath)
        {
            displayedLogo = appearance.LogoImagePath;
            stampLogo.Source = !string.IsNullOrWhiteSpace(displayedLogo) && File.Exists(displayedLogo) && new FileInfo(displayedLogo).Length is > 0 and <= 2_000_000 && Uri.TryCreate(displayedLogo, UriKind.Absolute, out var imageUri) && imageUri.IsFile
                ? new BitmapImage(imageUri) { DecodePixelWidth = 240 } : null;
        }
        stampLogo.Visibility = stampLogo.Source is null ? Visibility.Collapsed : Visibility.Visible;
        bool sideImage = stampLogo.Source is not null && appearance.LogoPosition is "Left" or "Right";
        stampLettering.Width = Math.Max(1, stamp.Width - 2 * padding - (sideImage ? stampLogo.MaxWidth + 6 : 0));
        stampLettering.Children.Clear();
        foreach (var line in viewModel.StampLines)
        {
            var text = new TextBlock { Text = line.Text, TextWrapping = TextWrapping.Wrap, Foreground = Brush(appearance.TextColor),
                FontFamily = new FontFamily(appearance.FontFamily), FontSize = Math.Max(0.1, appearance.FontSize * scale) };
            stampLettering.Children.Add(new Border { Child = text, BorderBrush = text.Foreground, BorderThickness = new Thickness(line.Boxed ? scale * 0.6 : 0),
                Padding = new Thickness(line.Boxed ? scale * 2 : 0, line.Boxed ? scale : 0, line.Boxed ? scale * 2 : 0, line.Boxed ? scale : 0), HorizontalAlignment = HorizontalAlignment.Left });
        }
    }
    private void StampPressed(object sender, PointerRoutedEventArgs e) { if (IsPanGesture(e, preview)) return; drag = e.GetCurrentPoint(pageCanvas).Position; stamp.CapturePointer(e.Pointer); e.Handled = true; }
    private void StampMoved(object sender, PointerRoutedEventArgs e) { if (drag is not { } old) return; var next = e.GetCurrentPoint(pageCanvas).Position; viewModel.MoveStamp((next.X - old.X) / pageCanvas.Width, (next.Y - old.Y) / pageCanvas.Height); drag = next; }
    private void StampReleased(object sender, PointerRoutedEventArgs e) { drag = null; stamp.ReleasePointerCapture(e.Pointer); }
    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(() => ViewModelChanged(sender, e)); return; }
        if (e.PropertyName is null or nameof(MainViewModel.ThemePreference)) ApplyTheme();
        if (e.PropertyName is null or nameof(MainViewModel.Error) or nameof(MainViewModel.TrustNotice)) UpdateStatus();
        if (e.PropertyName is null or nameof(MainViewModel.Appearance) or nameof(MainViewModel.StampText)) UpdateStamp();
        if (currentModule == "signature" && e.PropertyName == nameof(MainViewModel.DefaultPage)) _ = ShowConfiguredPageAsync();
    }
    private void UpdateStatus() { error.Message = viewModel.Error; error.IsOpen = viewModel.Error.Length > 0; trust.Message = viewModel.TrustNotice; trust.IsOpen = viewModel.TrustNotice.Contains("required", StringComparison.OrdinalIgnoreCase); }
    private void ApplyTheme()
    {
        root.RequestedTheme = viewModel.ThemePreference switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        navigation.RequestedTheme = root.RequestedTheme;
        ApplyTitleBarTheme();
    }

    private void ApplyTitleBarTheme()
    {
        if (titleBarThemeSettings is null || exiting) return;

        var caption = AppWindow.TitleBar;
        bool dark = root.ActualTheme == ElementTheme.Dark;
        bool highContrast = titleBarThemeSettings.HighContrast;
        Color foreground = dark ? Colors.White : Colors.Black;
        byte inactive = dark ? (byte)160 : (byte)96;

        caption.PreferredTheme = highContrast ? TitleBarTheme.UseDefaultAppMode : dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        caption.ButtonBackgroundColor = caption.ButtonInactiveBackgroundColor = highContrast ? null : Colors.Transparent;
        caption.ButtonForegroundColor = caption.ButtonHoverForegroundColor = caption.ButtonPressedForegroundColor = highContrast ? null : foreground;
        caption.ButtonInactiveForegroundColor = highContrast ? null : Color.FromArgb(255, inactive, inactive, inactive);
        caption.ButtonHoverBackgroundColor = highContrast ? null : Color.FromArgb(24, foreground.R, foreground.G, foreground.B);
        caption.ButtonPressedBackgroundColor = highContrast ? null : Color.FromArgb(16, foreground.R, foreground.G, foreground.B);
    }
    private static Color ParseColor(string value) => value.Length == 7 && uint.TryParse(value.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out uint rgb) ? Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : Color.FromArgb(255, 255, 255, 255);
    private static SolidColorBrush Brush(string value) => new(ParseColor(value));
    [Microsoft.UI.Xaml.Data.Bindable]
    public sealed record DocumentChoice(string Path) { public string Name => System.IO.Path.GetFileName(Path); }
    private sealed class ColorValueConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) => ParseColor(value as string ?? "#FFFFFF");
        public object ConvertBack(object value, Type targetType, object parameter, string language) => value is Color color ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : "#FFFFFF";
    }
}
