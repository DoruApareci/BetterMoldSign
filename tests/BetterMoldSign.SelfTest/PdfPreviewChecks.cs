using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Reflection;
using BetterMoldSign.Core;
using BetterMoldSign.Server;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

internal static class PdfPreviewChecks
{
    public static async Task Run()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await CheckNavigation(); completed.TrySetResult(); }
                catch (Exception error) { completed.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Synthetic PDF preview checks" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check(thread.Join(TimeSpan.FromSeconds(2)), "The synthetic preview dispatcher did not stop.");
        Console.WriteLine("PDF preview checks passed: navigation, profile selection/binding, request-only placement and approval gating.");
    }

    private static async Task CheckNavigation()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Synthetic preview check", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var document = new PdfDocument();
        AddPage(document, 300, 600, XBrushes.Red);
        AddPage(document, 600, 300, XBrushes.Blue);
        using var bytes = new MemoryStream();
        document.Save(bytes, closeStream: false);
        CheckWindowThemes(certificate, bytes.ToArray());
        await CheckFitAndZoom(certificate, bytes.ToArray(), "Light");
        await CheckFitAndZoom(certificate, bytes.ToArray(), "Dark");
        await CheckProfileSelection(certificate, bytes.ToArray());
        await CheckCertificateSelection(certificate, bytes.ToArray());
        using var viewModel = new PdfSigningApprovalViewModel("Synthetic test", certificate, bytes.ToArray(),
            new PdfSignatureAppearanceOptions { PageNumber = 1 });
        await viewModel.LoadAsync();
        Check(viewModel.CanApprove && viewModel.PageCount == 2 && viewModel.PageIndex == 0,
            "The first synthetic PDF page could not be loaded: " + viewModel.Error);
        Check(viewModel.PreviewHeight > viewModel.PreviewWidth && CenterIs(viewModel.PageImage!, red: true),
            "The first page preview does not match the selected portrait red page.");

        bool attemptedPrevious = false;
        bool navigationDisabledDuringRender = false;
        var nextRendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler navigation = (_, change) =>
        {
            if (!attemptedPrevious && change.PropertyName == nameof(viewModel.Error) && viewModel.PageIndex == 1
                && viewModel.Error == "Rendering PDF page…")
            {
                attemptedPrevious = true;
                navigationDisabledDuringRender = !viewModel.CanApprove
                    && !viewModel.NextPageCommand.CanExecute(null) && !viewModel.PreviousPageCommand.CanExecute(null);
                viewModel.PreviousPageCommand.Execute(null);
            }
            if (attemptedPrevious && change.PropertyName == nameof(viewModel.CanApprove) && viewModel.CanApprove)
                nextRendered.TrySetResult();
        };
        viewModel.PropertyChanged += navigation;
        try
        {
            viewModel.NextPageCommand.Execute(null);
            await nextRendered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { viewModel.PropertyChanged -= navigation; }
        Check(attemptedPrevious && navigationDisabledDuringRender, "Navigation or approval remained enabled during PDF rendering.");
        Check(viewModel.PageIndex == 1 && viewModel.Appearance.PageNumber == 2 && viewModel.PreviewWidth > viewModel.PreviewHeight
            && CenterIs(viewModel.PageImage!, red: false), "Rapid next/previous navigation paired a page selection with the wrong image.");

        bool closedDuringRender = false;
        bool approvedAfterClose = false;
        var closeFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler closing = (_, change) =>
        {
            if (!closedDuringRender && change.PropertyName == nameof(viewModel.Error) && viewModel.Error == "Rendering PDF page…")
            {
                closedDuringRender = true;
                viewModel.Dispose();
            }
            if (closedDuringRender && change.PropertyName == nameof(viewModel.CanApprove))
            {
                approvedAfterClose |= viewModel.CanApprove;
                if (viewModel.PageCount == 0) closeFinished.TrySetResult();
            }
        };
        viewModel.PropertyChanged += closing;
        try
        {
            viewModel.PreviousPageCommand.Execute(null);
            await closeFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { viewModel.PropertyChanged -= closing; }
        Check(closedDuringRender && !approvedAfterClose && !viewModel.CanApprove && viewModel.PageImage is null
            && !viewModel.PreviousPageCommand.CanExecute(null) && !viewModel.NextPageCommand.CanExecute(null),
            "Closing during rendering restored a preview, navigation or approval state.");
    }

    private static async Task CheckFitAndZoom(X509Certificate2 certificate, byte[] pdfBytes, string theme)
    {
        var defaults = new PdfSignatureAppearanceOptions { PageNumber = 1 };
        var alternate = defaults.Copy(); alternate.CustomText = "Alternative appearance";
        var window = new PdfSigningApprovalWindow("Synthetic layout check", certificate, pdfBytes, defaults, applicationTheme: theme, requiresPin: true,
            profiles: [new("first", "First profile", defaults, true), new("second", "Second profile", alternate, false)]);
        var model = (PdfSigningApprovalViewModel)window.DataContext;
        try
        {
            _ = new WindowInteropHelper(window).EnsureHandle();
            await model.LoadAsync();
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(950, 700)); content.Arrange(new Rect(0, 0, 950, 700)); content.UpdateLayout();
            var scroll = (ScrollViewer)window.FindName("PreviewScroll");
            var page = (FrameworkElement)window.FindName("PreviewPage");
            var scale = (ScaleTransform)window.FindName("PreviewScale");
            var pin = (PasswordBox)window.FindName("TokenPin");
            var approve = (Button)window.FindName("ApproveButton");
            var picker = (ComboBox)window.FindName("AppearanceProfilePicker");
            Check(picker.IsEnabled && picker.Items.Count == 2, "The placement window did not bind its saved profile choices.");
            picker.SelectedIndex = 1;
            Check(model.Appearance.CustomText == alternate.CustomText && !model.CanApprove,
                "The profile picker failed to apply an appearance or bypassed the required PIN.");
            picker.SelectedIndex = 0;
            Check(!model.CanApprove && approve.IsDefault && !approve.IsEnabled, "Enter must target approval but remain blocked without a PIN.");
            pin.Password = "synthetic";
            Check(model.CanApprove && approve.IsEnabled, "Enter approval becomes available after a local PIN and completed rendering.");
            pin.Clear();
            Check(!model.CanApprove && !approve.IsEnabled, "Clearing the PIN disables Enter approval while leaving preview navigation available.");
            double fit = scale.ScaleX;
            var nextButton = (Button)window.FindName("PreviewNext");
            var previousButton = (Button)window.FindName("PreviewPrevious");
            Check(nextButton.Template is not null && ReferenceEquals(nextButton.Template, approve.Template),
                "The " + theme + " preview toolbar fell back to a different button template than the signing window.");
            Check(ReferenceEquals(nextButton.Command, model.NextPageCommand) && ReferenceEquals(previousButton.Command, model.PreviousPageCommand)
                && (string)nextButton.ToolTip == model.NextText, "The preview toolbar lost page navigation or its localized tooltip.");
            ((Button)window.FindName("PreviewZoomIn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(scale.ScaleX > fit && !model.CanApprove, "The toolbar zoom did not work or bypassed PIN approval.");
            ((Button)window.FindName("PreviewZoomOut")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Math.Abs(scale.ScaleX - fit) < 0.001, "The toolbar zoom-out control did not restore scale.");
            Check(fit > 0 && model.PreviewWidth * fit <= scroll.ActualWidth + 1 && model.PreviewHeight * fit <= scroll.ActualHeight + 1,
                "The whole portrait page does not fit the finite preview viewport.");
            Point center = new(scroll.ActualWidth / 2, scroll.ActualHeight / 2);
            typeof(PdfSigningApprovalWindow).GetMethod("ZoomAt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [1.2, center]);
            content.UpdateLayout();
            Check(scale.ScaleX > fit && scroll.ScrollableHeight > 0, "Zoom did not enable page scrolling.");
            Point original = new(model.PreviewWidth / 4, model.PreviewHeight / 4);
            Point roundTrip = scroll.TranslatePoint(page.TranslatePoint(original, scroll), page);
            model.PlaceStamp(roundTrip.X, roundTrip.Y);
            Check(Math.Abs(model.Appearance.X - 0.25) < 0.00001 && Math.Abs(model.Appearance.Y - 0.25) < 0.00001,
                "Zoom changed the document-relative stamp position.");
            ((Button)window.FindName("PreviewFit")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            content.UpdateLayout();
            Check(Math.Abs(scale.ScaleX - fit) < 0.001 && scroll.ScrollableHeight <= 1 && scroll.ScrollableWidth <= 1,
                "Fit page did not restore a complete page view.");
            string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "signing-toolbar-check");
            Directory.CreateDirectory(directory);
            var render = new RenderTargetBitmap(950, 700, 96, 96, PixelFormats.Pbgra32); render.Render(content);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(render));
            using var output = File.Create(Path.Combine(directory, theme + ".png")); encoder.Save(output);
        }
        finally { window.Close(); model.Dispose(); }
    }

    private static async Task CheckProfileSelection(X509Certificate2 certificate, byte[] pdfBytes)
    {
        string path = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "approval-profiles-" + Guid.NewGuid().ToString("N"), "profile.db");
        var database = new ProfileDatabase(path);
        database.EnsureBuiltInSignatureProfiles();
        var custom = SignatureAppearancePresets.MoldSignStyle();
        custom.TextFields = [new() { Position = 2, Key = "Purpose", Value = "Preview check" }, new() { Position = 1, Value = "Ordered footer", Boxed = true }];
        string customId = database.SaveSignatureProfile(null, "Custom row check", custom);
        var profiles = database.GetSignatureProfiles();
        var unavailable = new PdfSignatureAppearanceOptions { LogoImagePath = Path.Combine(Path.GetDirectoryName(path)!, "missing.png") };
        var choices = profiles.Append(new SignatureAppearanceProfile("unavailable", "Unavailable image", unavailable, false)).ToArray();
        var initial = profiles.Single(value => value.IsActive);
        string saved = System.Text.Json.JsonSerializer.Serialize(database.LoadSettings().PdfSignatureAppearance);
        using var model = new PdfSigningApprovalViewModel("Synthetic profile check", certificate, pdfBytes, initial.Appearance, choices);
        var style = model.AppearanceProfiles.Single(value => value.Id == SignatureAppearancePresets.MoldSignStyleId);
        Check(model.SelectedAppearanceProfile.Id == initial.Id && !model.CanSelectAppearanceProfile,
            "The initial saved profile was not identified, or selection was enabled before rendering.");
        model.SelectedAppearanceProfile = style;
        Check(model.SelectedAppearanceProfile.Id == initial.Id, "A profile was changed while the preview was unavailable.");
        await model.LoadAsync();
        Check(model.CanSelectAppearanceProfile, "Saved profiles are unavailable after rendering.");
        model.PlaceStamp(model.PreviewWidth * 0.95, model.PreviewHeight * 0.95);
        using var sourceStream = new MemoryStream(pdfBytes);
        using var sourcePdf = PdfSharp.Pdf.IO.PdfReader.Open(sourceStream, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        var sourcePage = sourcePdf.Pages[model.PageIndex];
        var physical = style.Appearance.SizeOnPage(sourcePage.Width.Point, sourcePage.Height.Point);
        double left = Math.Min(model.Appearance.X, 1 - physical.Width);
        double top = Math.Min(model.Appearance.Y, 1 - physical.Height);
        int page = model.PageIndex;
        var changes = new HashSet<string?>();
        model.PropertyChanged += (_, change) => changes.Add(change.PropertyName);
        model.PinReady = false;
        model.SelectedAppearanceProfile = style;
        Check(model.Appearance.FontFamily == "Times New Roman" && model.HasLogo && model.HasFooter
            && model.LogoDock == Dock.Right && model.StampBorderThickness.Left == 0 && model.FooterBorderThickness.Left == 1,
            "Selecting a profile did not apply its complete appearance.");
        Check(model.PageIndex == page && model.Appearance.PageNumber == page + 1
            && Math.Abs(model.Appearance.X - left) < 0.00001 && Math.Abs(model.Appearance.Y - top) < 0.00001,
            "Selecting a larger profile changed the page or placed the stamp outside it.");
        Check(!model.CanApprove && changes.Contains(nameof(model.Appearance)) && changes.Contains(nameof(model.LogoImagePath))
            && changes.Contains(nameof(model.HasFooter)) && changes.Contains(nameof(model.StampWidth)),
            "Profile selection bypassed the PIN requirement or failed to notify the preview.");
        model.PinReady = true;
        Check(model.CanApprove, "A valid selected profile could not be approved after local PIN readiness.");
        Check(Math.Abs(model.StampWidth / model.PreviewWidth * sourcePage.Width.Point * 25.4 / 72 - 58.8) < 0.01
            && Math.Abs(model.StampHeight / model.PreviewHeight * sourcePage.Height.Point * 25.4 / 72 - 20.79) < 0.01,
            "Approval preview does not preserve physical millimetre dimensions.");
        model.SelectedAppearanceProfile = model.AppearanceProfiles.Single(value => value.Id == customId);
        Check(model.PreviewLines[2] == new SignatureTextLine("Ordered footer", true)
            && model.PreviewLines[3].Text == "Purpose: Preview check", "Approval preview did not use the selected profile's custom rows.");
        model.SelectedAppearanceProfile = style;
        Check(style.Appearance.X == profiles.Single(value => value.Id == style.Id).Appearance.X
            && System.Text.Json.JsonSerializer.Serialize(database.LoadSettings().PdfSignatureAppearance) == saved,
            "Request placement mutated a saved profile or the global default.");

        bool blockedDuringRender = false;
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler rendering = (_, change) =>
        {
            if (change.PropertyName == nameof(model.Error) && model.Error == "Rendering PDF page…")
            {
                model.SelectedAppearanceProfile = model.AppearanceProfiles.Single(value => value.Id == initial.Id);
                blockedDuringRender = !model.CanSelectAppearanceProfile && !model.CanApprove && model.SelectedAppearanceProfile.Id == style.Id;
            }
            if (change.PropertyName == nameof(model.CanSelectAppearanceProfile) && model.CanSelectAppearanceProfile) rendered.TrySetResult();
        };
        model.PropertyChanged += rendering;
        try { model.PreviousPageCommand.Execute(null); await rendered.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { model.PropertyChanged -= rendering; }
        Check(blockedDuringRender, "A rendering page accepted another signature profile.");

        model.SelectedAppearanceProfile = model.AppearanceProfiles.Single(value => value.Id == "unavailable");
        Check(!model.CanApprove && model.Error.Length > 0 && model.SelectedAppearanceProfile.Id == style.Id,
            "An unavailable profile was silently approved or replaced the reviewed appearance.");
        var invalidRendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler invalidNavigation = (_, change) =>
        {
            if (change.PropertyName == nameof(model.CanSelectAppearanceProfile) && model.CanSelectAppearanceProfile) invalidRendered.TrySetResult();
        };
        model.PropertyChanged += invalidNavigation;
        try { model.NextPageCommand.Execute(null); await invalidRendered.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { model.PropertyChanged -= invalidNavigation; }
        Check(!model.CanApprove && model.Error.Length > 0, "Page navigation cleared an invalid-profile approval block.");
        model.SelectedAppearanceProfile = style;
        Check(model.CanApprove && model.Error.Length == 0, "Reselecting a valid profile did not recover from an unavailable image.");

        var draft = initial.Appearance.Copy(); draft.CustomText = "Unsaved request appearance";
        using var request = new PdfSigningApprovalViewModel("Synthetic draft check", certificate, pdfBytes, draft, profiles);
        Check(request.SelectedAppearanceProfile.Name == "Current request" && request.Appearance.CustomText == draft.CustomText,
            "An unsaved request appearance was silently replaced by a saved profile.");
        using var fallback = new PdfSigningApprovalViewModel("Synthetic no-DB check", certificate, pdfBytes, draft);
        Check(!fallback.HasProfileChoices && fallback.Appearance.CustomText == draft.CustomText,
            "The no-database fallback invented profile choices or changed the request.");

        model.SelectedAppearanceProfile = model.AppearanceProfiles.Single(value => value.Id == initial.Id);
        Check(model.Appearance.FontFamily == initial.Appearance.FontFamily && model.HasFooter == false && !model.HasLogo,
            "Switching back left the previous profile's image or footer visible.");
        model.Dispose();
        model.SelectedAppearanceProfile = style;
        Check(!model.CanSelectAppearanceProfile && !model.CanApprove && model.SelectedAppearanceProfile.Id == initial.Id,
            "A closed approval accepted another profile selection.");
    }

    private static void CheckWindowThemes(X509Certificate2 certificate, byte[] pdfBytes)
    {
        Color? lightBackground = null;
        Color? darkBackground = null;
        var appearance = new PdfSignatureAppearanceOptions { BackgroundColor = "#112233", TextColor = "#FAFAFA" };
        foreach (string theme in new[] { "Light", "Dark", "System" })
        {
            var window = new PdfSigningApprovalWindow("Synthetic theme check", certificate, pdfBytes, appearance, theme);
            try
            {
                // WPF defers a window's Fluent dictionary until its native source exists.
                _ = new WindowInteropHelper(window).EnsureHandle();
                Check(!((Button)window.FindName("ApproveButton")).IsDefault,
                    "A dialog without a local PIN must not gain automatic Enter approval.");
#pragma warning disable WPF0001 // Test the same built-in theme API used by signing windows.
                Check(window.ThemeMode.ToString() == theme, "The signing window ignored its configured theme.");
#pragma warning restore WPF0001
                foreach (string resource in new[] { "ApplicationBackgroundBrush", "CardBackgroundFillColorDefaultBrush",
                    "ControlStrokeColorDefaultBrush", "TextFillColorPrimaryBrush", "TextFillColorSecondaryBrush",
                    "AccentFillColorDefaultBrush", "TextOnAccentFillColorPrimaryBrush", "SystemFillColorCriticalBrush" })
                    Check(window.TryFindResource(resource) is Brush, "The signing window could not resolve theme resource " + resource + ".");
                var background = (SolidColorBrush)window.FindResource("ApplicationBackgroundBrush");
                if (theme == "Light") lightBackground = background.Color;
                if (theme == "Dark") darkBackground = background.Color;
                Check(window.Appearance.BackgroundColor == appearance.BackgroundColor && window.Appearance.TextColor == appearance.TextColor,
                    "The application theme changed the configured PDF stamp colors.");
            }
            finally { window.Close(); }
        }
        if (!SystemParameters.HighContrast)
            Check(lightBackground != darkBackground, "Light and dark signing windows used the same background.");
    }

    private static async Task CheckCertificateSelection(X509Certificate2 certificate, byte[] pdfBytes)
    {
        using var key = RSA.Create(2048);
        using var other = new CertificateRequest("CN=Second preview signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var windows = new PdfSigningCertificateChoice(WindowsCertificates.Describe(certificate, "MSCSP", "first", true, false), false);
        var token = new PdfSigningCertificateChoice(WindowsCertificates.Describe(other, "PCSC:EPASS2003:synthetic", "second", false, false), true);
        var window = new PdfSigningApprovalWindow("Synthetic choice check", certificate, pdfBytes, new PdfSignatureAppearanceOptions(), "Light", certificates: [windows, token]);
        var model = (PdfSigningApprovalViewModel)window.DataContext;
        try
        {
            await model.LoadAsync();
            Check(model.CanApprove && model.SelectedCertificate == windows, "Initial offered certificate did not initialize review.");
            var pin = (PasswordBox)window.FindName("TokenPin");
            model.SelectedCertificate = token;
            Check(!model.CanApprove && model.CertificateName == token.Name && model.CertificateId == token.Sha256
                && ((FrameworkElement)window.FindName("PinEntry")).Visibility == Visibility.Visible
                && ((Button)window.FindName("ApproveButton")).IsDefault, "Token selection did not update identity/PIN/Enter state.");
            pin.Password = "synthetic-test-only";
            Check(model.CanApprove && model.PreviewText.Contains(token.Name, StringComparison.Ordinal), "Selected signer did not update approval and stamp preview.");
            model.SelectedCertificate = windows;
            using var cleared = pin.SecurePassword;
            Check(cleared.Length == 0 && model.CanApprove && ((FrameworkElement)window.FindName("PinEntry")).Visibility == Visibility.Collapsed
                && !((Button)window.FindName("ApproveButton")).IsDefault, "Certificate switch retained PIN or automatic approval.");
            model.SelectedCertificate = new PdfSigningCertificateChoice(token.Certificate, true);
            Check(model.SelectedCertificate == windows, "Review accepted a certificate outside the offered list.");
        }
        finally { window.Close(); }
    }

    private static void AddPage(PdfDocument document, int width, int height, XBrush color)
    {
        PdfPage page = document.AddPage();
        page.Width = XUnit.FromPoint(width);
        page.Height = XUnit.FromPoint(height);
        using XGraphics graphics = XGraphics.FromPdfPage(page);
        graphics.DrawRectangle(color, 0, 0, width, height);
    }

    private static bool CenterIs(BitmapSource source, bool red)
    {
        var image = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        byte[] pixel = new byte[4];
        image.CopyPixels(new Int32Rect(image.PixelWidth / 2, image.PixelHeight / 2, 1, 1), pixel, 4, 0);
        return red ? pixel[2] > 220 && pixel[0] < 30 && pixel[1] < 30 : pixel[0] > 220 && pixel[1] < 30 && pixel[2] < 30;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("PDF preview check failed: " + message);
    }
}
