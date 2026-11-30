using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private Action<string>? previewErrorHandler;
    private Action? previewInteraction;
    private Action? togglePreviewInformation;
    private void ShowPreviewError(string message)
    {
        if (previewErrorHandler is { } report) report(message);
        else ShowError(message);
    }
    private Point? panStart;
    private double panHorizontal;
    private double panVertical;

    private void UpdateStampImagePosition(string position)
    {
        bool side = position is "Left" or "Right";
        stampLogo.MaxWidth = Math.Max(1, stamp.Width - stamp.Padding.Left - stamp.Padding.Right) * (side ? 0.28 : 1);
        stampLogo.MaxHeight = Math.Max(1, stamp.Height - stamp.Padding.Top - stamp.Padding.Bottom - 6) * (side ? 1 : 0.28);
        if (displayedLogoPosition == position) return;
        displayedLogoPosition = position;
        var grid = (Grid)stamp.Child;
        grid.ColumnDefinitions.Clear(); grid.RowDefinitions.Clear();
        Grid.SetColumn(stampLogo, 0); Grid.SetColumn(stampLetteringHost, 0); Grid.SetRow(stampLogo, 0); Grid.SetRow(stampLetteringHost, 0);
        bool first = position is "Left" or "Top";
        if (side)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = first ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = first ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(stampLogo, first ? 0 : 1); Grid.SetColumn(stampLetteringHost, first ? 1 : 0);
        }
        else
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = first ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = first ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow(stampLogo, first ? 0 : 1); Grid.SetRow(stampLetteringHost, first ? 1 : 0);
        }
        stampLogo.Margin = position switch { "Right" => new Thickness(6, 0, 0, 0), "Top" => new Thickness(0, 0, 0, 4), "Bottom" => new Thickness(0, 4, 0, 0), _ => new Thickness(0, 0, 6, 0) };
    }

    private void AddPreview(Grid layout)
    {
        var panel = CreatePreviewPanel();
        Grid.SetColumn(panel, 1); layout.Children.Add(panel);
    }

    private Grid CreatePreviewPanel(bool overlayMode = false)
    {
        DetachPreview();
        preview.Margin = overlayMode ? new Thickness(0, 0, 0, 64) : new Thickness(0);
        var panel = new Grid();
        panel.Children.Add(preview);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        Task Interact(Func<Task> action) { previewInteraction?.Invoke(); return action(); }
        if (currentModule == "signature") buttons.Children.Add(IconButton(Symbol.OpenFile, "Choose preview document", OpenDocumentAsync));
        buttons.Children.Add(IconButton(Symbol.Back, "Previous page", () => Interact(() => TurnPageAsync(-1))));
        pageLabel.VerticalAlignment = VerticalAlignment.Center; pageLabel.Margin = new Thickness(6, 0, 6, 0); buttons.Children.Add(pageLabel);
        buttons.Children.Add(IconButton(Symbol.Forward, "Next page", () => Interact(() => TurnPageAsync(1))));
        buttons.Children.Add(IconButton(Symbol.ZoomOut, "Zoom out", () => Interact(() => ZoomPreviewAsync(-0.25f))));
        buttons.Children.Add(IconButton(Symbol.ZoomIn, "Zoom in", () => Interact(() => ZoomPreviewAsync(0.25f))));
        buttons.Children.Add(IconButton(Symbol.FullScreen, "Fit whole page", () => Interact(() => { preview.ChangeView(0, 0, 1, true); FitPreview(); return Task.CompletedTask; })));
        if (overlayMode)
        {
            var details = IconButton(Symbol.Help, "Show or hide file details", () => { togglePreviewInformation?.Invoke(); return Task.CompletedTask; }, "Show or hide file details (I)");
            details.Content = new FontIcon { Glyph = "\uE946", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 16 };
            buttons.Children.Add(details);
        }
        if (currentModule == "signature") buttons.Children.Add(IconButton(Symbol.Accept, "Use this page for the signature", () => { viewModel.DefaultPage = pageIndex + 1; return Task.CompletedTask; }));
        var toolbar = overlayMode
            ? new Border { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(220, 24, 24, 24)), CornerRadius = new CornerRadius(12), Padding = new Thickness(5) }
            : (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource SolidBackgroundFillColorBaseBrush}' CornerRadius='12' Padding='5' Opacity='0.94' />");
        toolbar.Child = buttons; toolbar.HorizontalAlignment = HorizontalAlignment.Center; toolbar.VerticalAlignment = VerticalAlignment.Bottom; toolbar.Margin = new Thickness(10);
        ToolTipService.SetToolTip(preview, overlayMode ? null : BetterMoldSign.Core.AppText.Text("Scroll to move vertically. Hold Ctrl and drag with the left mouse button, or drag with the middle button, to pan. Ctrl + wheel or pinch zooms."));
        panel.Children.Add(toolbar);
        return panel;
    }

    private void DetachPreview()
    {
        if (preview.Parent is Panel parent) parent.Children.Remove(preview);
        if (pageLabel.Parent is Panel labelParent) labelParent.Children.Remove(pageLabel);
    }

    private Task ZoomPreviewAsync(float delta)
    {
        preview.ChangeView(null, null, Math.Clamp(preview.ZoomFactor + delta, preview.MinZoomFactor, preview.MaxZoomFactor), true);
        return Task.CompletedTask;
    }

    private static bool IsPanGesture(PointerRoutedEventArgs args, UIElement relativeTo)
    {
        var properties = args.GetCurrentPoint(relativeTo).Properties;
        return properties.IsMiddleButtonPressed || properties.IsLeftButtonPressed && args.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);
    }

    private void ConfigurePreviewPanning()
    {
        preview.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            previewInteraction?.Invoke();
            if (!IsPanGesture(args, preview)) return;
            panStart = args.GetCurrentPoint(preview).Position;
            panHorizontal = preview.HorizontalOffset; panVertical = preview.VerticalOffset;
            preview.CapturePointer(args.Pointer); args.Handled = true;
        }), true);
        preview.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => previewInteraction?.Invoke()), true);
        preview.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) =>
        {
            if (panStart is not { } start) return;
            Point point = args.GetCurrentPoint(preview).Position;
            preview.ChangeView(Math.Clamp(panHorizontal + start.X - point.X, 0, preview.ScrollableWidth),
                Math.Clamp(panVertical + start.Y - point.Y, 0, preview.ScrollableHeight), null, true);
            args.Handled = true;
        }), true);
        preview.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, args) =>
        {
            if (panStart is null) return;
            panStart = null; preview.ReleasePointerCapture(args.Pointer); args.Handled = true;
        }), true);
        preview.PointerCaptureLost += (_, _) => panStart = null;
    }
}
