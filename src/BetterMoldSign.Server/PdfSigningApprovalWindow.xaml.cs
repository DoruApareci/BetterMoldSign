using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

public partial class PdfSigningApprovalWindow : Window
{
    private const int MouseWheelMessage = 0x020A;
    private const int ControlKey = 0x0008;
    private readonly PdfSigningApprovalViewModel viewModel;
    private bool fittingPage = true;
    private Vector stampGrabOffset;
    private Point? panStart;
    private Vector panOffsets;
    private MouseButton panButton;

    public PdfSigningApprovalWindow(string requester, System.Security.Cryptography.X509Certificates.X509Certificate2 certificate,
        byte[] pdfBytes, PdfSignatureAppearanceOptions defaults, string applicationTheme = "System", bool requiresPin = false,
        IReadOnlyList<SignatureAppearanceProfile>? profiles = null, IReadOnlyList<PdfSigningCertificateChoice>? certificates = null)
    {
        InitializeComponent();
        SigningWindowTheme.Apply(this, applicationTheme);
        viewModel = new PdfSigningApprovalViewModel(requester, certificate, pdfBytes, defaults, profiles, certificates);
        PinEntry.Visibility = requiresPin ? Visibility.Visible : Visibility.Collapsed;
        viewModel.PinReady = !requiresPin;
        ApproveButton.IsDefault = requiresPin;
        viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(viewModel.PageImage)) RefreshPreviewZoom();
            if (change.PropertyName == nameof(viewModel.SelectedCertificate))
            {
                TokenPin.Clear();
                bool needsPin = viewModel.SelectedCertificate?.RequiresPin == true;
                PinEntry.Visibility = needsPin ? Visibility.Visible : Visibility.Collapsed;
                viewModel.PinReady = !needsPin;
                ApproveButton.IsDefault = needsPin;
            }
        };
        DataContext = viewModel;
        Loaded += async (_, _) => await viewModel.LoadAsync();
        Closed += (_, _) => viewModel.Dispose();
    }

    public PdfSignatureAppearanceOptions Appearance => viewModel.Appearance;
    public PdfSigningCertificateChoice? SelectedCertificate => viewModel.SelectedCertificate;
    public string? AppearanceProfileName => viewModel.SelectedAppearanceProfile is { Id.Length: > 0 } selected ? selected.Name : null;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(PreviewInputHook);
    }

    private void FitPage_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.PageImage is null) return;
        fittingPage = true;
        PreviewScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        PreviewScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        RefreshPreviewZoom();
    }
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomAt(1.25, new Point(PreviewScroll.ViewportWidth / 2, PreviewScroll.ViewportHeight / 2));
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomAt(0.8, new Point(PreviewScroll.ViewportWidth / 2, PreviewScroll.ViewportHeight / 2));

    private void PreviewScroll_SizeChanged(object sender, SizeChangedEventArgs e) => RefreshPreviewZoom();

    private double FitScale => Math.Min(1, Math.Min(PreviewScroll.ActualWidth / viewModel.PreviewWidth,
        PreviewScroll.ActualHeight / viewModel.PreviewHeight));

    private void RefreshPreviewZoom()
    {
        if (viewModel.PageImage is null)
        {
            ZoomLabel.Text = "—";
            return;
        }

        if (fittingPage && FitScale > 0) SetScale(FitScale);
        ZoomLabel.Text = PreviewScale.ScaleX.ToString("P0");
    }

    private void SetScale(double scale)
    {
        PreviewScale.ScaleX = PreviewScale.ScaleY = scale;
        ZoomLabel.Text = scale.ToString("P0");
    }

    private IntPtr PreviewInputHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Windows can deliver touchpad pinch as a wheel message with MK_CONTROL without a Ctrl key event.
        if (message != MouseWheelMessage || (wParam.ToInt64() & ControlKey) == 0 || !PreviewScroll.IsArrangeValid)
            return IntPtr.Zero;

        long position = lParam.ToInt64();
        Point origin = PreviewScroll.PointFromScreen(new Point((short)position, (short)(position >> 16)));
        if (new Rect(PreviewScroll.RenderSize).Contains(origin))
        {
            int delta = (short)(wParam.ToInt64() >> 16);
            ZoomAt(Math.Pow(1.2, delta / (double)Mouse.MouseWheelDeltaForOneLine), origin);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void PreviewScroll_ManipulationStarting(object sender, ManipulationStartingEventArgs e)
    {
        e.ManipulationContainer = PreviewScroll;
        e.Mode = ManipulationModes.Scale;
    }

    private void PreviewScroll_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
    {
        ZoomAt(e.DeltaManipulation.Scale.X, e.ManipulationOrigin);
        e.Handled = true;
    }

    private void ZoomAt(double factor, Point origin)
    {
        if (viewModel.PageImage is null || !double.IsFinite(factor) || factor <= 0 || FitScale <= 0) return;

        double scale = Math.Clamp(PreviewScale.ScaleX * factor, FitScale / 2, 4);
        if (scale == PreviewScale.ScaleX) return;

        Point documentPoint = PreviewScroll.TranslatePoint(origin, PreviewPage);
        fittingPage = false;
        PreviewScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        PreviewScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        SetScale(scale);
        PreviewScroll.UpdateLayout();

        Vector shift = PreviewPage.TranslatePoint(documentPoint, PreviewScroll) - origin;
        PreviewScroll.ScrollToHorizontalOffset(PreviewScroll.HorizontalOffset + shift.X);
        PreviewScroll.ScrollToVerticalOffset(PreviewScroll.VerticalOffset + shift.Y);
    }

    private void Stamp_DragStarted(object sender, DragStartedEventArgs e) =>
        stampGrabOffset = new Vector(e.HorizontalOffset, e.VerticalOffset);

    private void Stamp_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Point position = Mouse.GetPosition(PreviewPage) - stampGrabOffset;
        viewModel.PlaceStamp(position.X, position.Y);
    }

    private void PreviewScroll_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle && (e.ChangedButton != MouseButton.Left || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))) return;
        if (!PreviewScroll.CaptureMouse()) return;
        panButton = e.ChangedButton;
        panStart = e.GetPosition(PreviewScroll);
        panOffsets = new Vector(PreviewScroll.HorizontalOffset, PreviewScroll.VerticalOffset);
        PreviewScroll.Cursor = Cursors.ScrollAll;
        e.Handled = true;
    }

    private void PreviewScroll_MouseMove(object sender, MouseEventArgs e)
    {
        if (panStart is not Point origin) return;
        Vector delta = e.GetPosition(PreviewScroll) - origin;
        PreviewScroll.ScrollToHorizontalOffset(panOffsets.X - delta.X);
        PreviewScroll.ScrollToVerticalOffset(panOffsets.Y - delta.Y);
        e.Handled = true;
    }

    private void PreviewScroll_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (panStart is null || e.ChangedButton != panButton) return;
        PreviewScroll.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void PreviewScroll_LostMouseCapture(object sender, MouseEventArgs e)
    {
        panStart = null;
        PreviewScroll.Cursor = null;
    }

    private void TokenPin_Changed(object sender, RoutedEventArgs e)
    {
        if (viewModel is null || PinEntry.Visibility != Visibility.Visible) return;
        using var value = TokenPin.SecurePassword;
        viewModel.PinReady = value.Length > 0;
    }

    private void Approve_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.CanApprove) DialogResult = true;
    }
}
