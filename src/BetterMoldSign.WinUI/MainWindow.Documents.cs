using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Core = BetterMoldSign.Core;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private bool documentPreviewOpen;

    private UIElement DocumentPage()
    {
        var layout = new Grid { RowSpacing = 16 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(Heading("Sign & verify"));
        if (viewModel.Documents.Count == 0)
        {
            var empty = DocumentDropTarget(empty: true);
            empty.VerticalAlignment = VerticalAlignment.Center;
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.MaxWidth = 560;
            Grid.SetRow(empty, 1); Grid.SetRowSpan(empty, 2); layout.Children.Add(empty);
            return layout;
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        actions.Children.Add(Button("Sign documents", async () => await viewModel.SignDocumentsAsync(ChooseSignedDestinationAsync)));
        actions.Children.Add(Button("Verify documents", viewModel.VerifyDocumentsAsync));
        Grid.SetRow(actions, 1); layout.Children.Add(actions);
        var dropContent = new Grid { RowSpacing = 12 };
        dropContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dropContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dropContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var dropHeader = DocumentDropTarget(empty: false);
        dropContent.Children.Add(dropHeader);
        var count = Text(Core.AppText.Format("{0} document(s) · Drag files to change the signing order.", viewModel.Documents.Count));
        Grid.SetRow(count, 1); dropContent.Children.Add(count);
        var list = new ListView
        {
            ItemsSource = viewModel.Documents, SelectionMode = ListViewSelectionMode.None,
            CanDragItems = true, CanReorderItems = true, AllowDrop = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Bind(list, ListViewBase.CanDragItemsProperty, nameof(viewModel.CanAct), BindingMode.OneWay);
        Bind(list, ListViewBase.CanReorderItemsProperty, nameof(viewModel.CanAct), BindingMode.OneWay);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, Core.AppText.Text("Documents in signing order"));
        // Keep the data item on the container; replace only the template's visual content.
        list.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><ContentControl HorizontalContentAlignment='Stretch' /></DataTemplate>");
        void PrepareRow(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.ItemContainer.ContentTemplateRoot is not ContentControl host)
            {
                if (!args.InRecycleQueue && args.Phase == 0) args.RegisterUpdateCallback(1, PrepareRow);
                return;
            }
            host.Content = args.InRecycleQueue ? null : args.Item is DocumentQueueItem item ? DocumentCard(item) : null;
            if (!args.InRecycleQueue && args.Item is DocumentQueueItem document)
                args.ItemContainer.SetBinding(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty,
                    new Binding { Source = document, Path = new PropertyPath(nameof(document.Name)), Mode = BindingMode.OneWay });
        }
        list.ContainerContentChanging += PrepareRow;
        ConfigureDocumentDrop(list);
        Grid.SetRow(list, 2); dropContent.Children.Add(list);
        var dropArea = Card(dropContent); dropArea.AllowDrop = true; ConfigureDocumentDrop(dropArea);
        Grid.SetRow(dropArea, 2); layout.Children.Add(dropArea);
        System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, _) =>
        {
            count.Text = Core.AppText.Format("{0} document(s) · Drag files to change the signing order.", viewModel.Documents.Count);
            if (viewModel.Documents.Count == 0 && currentModule == "documents") RebuildDocumentPage();
        };
        list.Loaded += (_, _) => viewModel.Documents.CollectionChanged += changed;
        list.Unloaded += (_, _) => viewModel.Documents.CollectionChanged -= changed;
        return layout;
    }

    private Border DocumentDropTarget(bool empty)
    {
        var content = new StackPanel { Spacing = 12, Orientation = empty ? Orientation.Vertical : Orientation.Horizontal };
        content.Children.Add(new SymbolIcon(Symbol.OpenFile) { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = Core.AppText.Text(empty ? "Choose or drop PDF files here" : "Drop more PDF files here"), FontSize = empty ? 22 : 16, TextWrapping = TextWrapping.Wrap });
        labels.Children.Add(Text("PDF · up to 10 MiB per document")); content.Children.Add(labels);
        var choose = Button(empty ? "Choose files…" : "Add files…", OpenDocumentAsync);
        choose.HorizontalAlignment = empty ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        choose.VerticalAlignment = VerticalAlignment.Center; content.Children.Add(choose);
        var drop = Card(content); drop.Padding = new Thickness(empty ? 32 : 16); drop.AllowDrop = true;
        if (!empty) { drop.Padding = new Thickness(0); drop.BorderThickness = new Thickness(0); }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(drop, Core.AppText.Text("Drop PDF documents here"));
        ConfigureDocumentDrop(drop); return drop;
    }

    private void ConfigureDocumentDrop(UIElement target)
    {
        target.DragOver += (_, args) =>
        {
            // Internal ListView moves retain their native Move operation.
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                args.AcceptedOperation = viewModel.CanAct ? DataPackageOperation.Copy : DataPackageOperation.None;
                args.Handled = true;
            }
        };
        target.Drop += async (_, args) =>
        {
            if (viewModel.IsBusy || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.Handled = true;
            try
            {
                var files = (await args.DataView.GetStorageItemsAsync()).OfType<Windows.Storage.StorageFile>();
                await SelectDocumentsAsync(files.Select(file => file.Path));
            }
            catch (Exception failure) { ShowError(failure.Message); }
        };
    }

    private UIElement DocumentCard(DocumentQueueItem item)
    {
        var body = new StackPanel { Spacing = 14 };
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new SymbolIcon(Symbol.Document) { VerticalAlignment = VerticalAlignment.Center });
        var metadata = new StackPanel { Spacing = 4 };
        TextBlock ItemText(string property, double size = 13)
        {
            var text = new TextBlock { FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
            text.SetBinding(TextBlock.TextProperty, new Binding { Source = item, Path = new PropertyPath(property), Mode = BindingMode.OneWay });
            return text;
        }
        var name = ItemText(nameof(item.Name), 17); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; metadata.Children.Add(name);
        var path = ItemText(nameof(item.Path)); path.Opacity = .7;
        path.SetBinding(ToolTipService.ToolTipProperty, new Binding { Source = item, Path = new PropertyPath(nameof(item.Path)), Mode = BindingMode.OneWay });
        metadata.Children.Add(path);
        var details = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        details.Children.Add(ItemText(nameof(item.FileSize))); details.Children.Add(ItemText(nameof(item.Message)));
        metadata.Children.Add(details); Grid.SetColumn(metadata, 1); header.Children.Add(metadata);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(IconButton(Symbol.View, "Preview document", () => ShowDocumentPreviewAsync(item)));
        var save = IconButton(Symbol.Save, "Save signed document", async () =>
        {
            if (await ChooseSignedDestinationAsync(item) is { } destination) await viewModel.SavePendingDocumentAsync(item, destination);
        });
        actions.Children.Add(save);
        actions.Children.Add(IconButton(Symbol.Delete, "Remove document from list", () => RemoveDocumentAsync(item)));
        Grid.SetColumn(actions, 2); header.Children.Add(actions); body.Children.Add(header);
        var results = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(results);
        void Refresh()
        {
            save.Visibility = item.State == DocumentWorkState.AwaitingSave ? Visibility.Visible : Visibility.Collapsed;
            results.Content = item.Report is null ? null : VerificationResult(item.Report, item.VerificationSummary);
        }
        PropertyChangedEventHandler changed = (_, args) =>
        {
            if (args.PropertyName is nameof(DocumentQueueItem.Report) or nameof(DocumentQueueItem.State)) Refresh();
        };
        var card = Card(body); card.Padding = new Thickness(18); card.Margin = new Thickness(0, 0, 0, 10);
        card.Loaded += (_, _) => { item.PropertyChanged += changed; Refresh(); };
        card.Unloaded += (_, _) => item.PropertyChanged -= changed;
        Refresh(); return card;
    }

    private UIElement VerificationResult(Core.DocumentVerificationReport report, string summary)
    {
        var content = new StackPanel { Spacing = 12 };
        var severity = !report.Parsed ? InfoBarSeverity.Error : report.Signatures.Count == 0 ? InfoBarSeverity.Warning :
            report.IsValid && !report.ModifiedAfterSigning ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        content.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = severity, Title = summary });
        if (report.Signatures.Count > 0)
        {
            var rows = new Grid { ColumnSpacing = 14, RowSpacing = 10 };
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            void AddRow(params string[] values)
            {
                int row = rows.RowDefinitions.Count; rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int column = 0; column < values.Length; column++)
                {
                    var text = new TextBlock { Text = values[column], TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                    if (row == 0) text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                    Grid.SetRow(text, row); Grid.SetColumn(text, column); rows.Children.Add(text);
                }
            }
            AddRow(Core.AppText.Text("Signer"), Core.AppText.Text("Organization"), Core.AppText.Text("Signature integrity"), Core.AppText.Text("Reported signing time"));
            foreach (var signature in report.Signatures)
                AddRow(signature.SignerName, string.IsNullOrEmpty(signature.Organization) ? "—" : signature.Organization,
                    Core.AppText.Text(signature.IntegrityValid ? "Verified" : "Failed"), signature.SigningTime?.ToLocalTime().ToString("g") ?? Core.AppText.Text("Not provided"));
            content.Children.Add(rows);
            content.Children.Add(Text("Integrity only. Certificate trust and revocation are not evaluated; signing times are reported by the document."));
        }
        if (report.Errors.Count > 0 && (report.Signatures.Count > 0 || !report.Parsed))
            content.Children.Add(new Expander { Header = Core.AppText.Text("Verification details"), Content = Text(string.Join("\n", report.Errors)),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        return content;
    }

    private async Task SelectDocumentsAsync(IEnumerable<string> paths)
    {
        if (currentModule == "signature")
        {
            if (paths.FirstOrDefault() is { } path) { await viewModel.LoadDocumentAsync(path); if (viewModel.Error.Length == 0) await LoadPreviewAsync(); }
            return;
        }
        bool empty = viewModel.Documents.Count == 0;
        await viewModel.AddDocumentsAsync(paths);
        if (empty && viewModel.Documents.Count > 0 && currentModule == "documents") RebuildDocumentPage();
    }

    private void RebuildDocumentPage()
    {
        DetachPreview(); page.Content = DocumentPage(); UpdateStamp();
    }

    private async Task<string?> ChooseSignedDestinationAsync(DocumentQueueItem item)
    {
        var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(item.OriginalPath) + ".signed" };
        picker.FileTypeChoices.Add(Core.AppText.Text("Signed PDF"), new[] { ".pdf" }); InitializePicker(picker);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private async Task RemoveDocumentAsync(DocumentQueueItem item)
    {
        if (viewModel.IsBusy) return;
        if (item.State == DocumentWorkState.AwaitingSave)
        {
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = Core.AppText.Text("Discard unsaved signed document?"), Content = item.Name,
                PrimaryButtonText = Core.AppText.Text("Discard and remove"), CloseButtonText = Core.AppText.Text("Cancel"), DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        viewModel.RemoveDocument(item, discardUnsaved: true);
    }

    private async Task ShowDocumentPreviewAsync(DocumentQueueItem item)
    {
        if (documentPreviewOpen || viewModel.IsBusy) return;
        documentPreviewOpen = true;
        var previousFocus = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root.XamlRoot) as Control;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlay = new Grid
        {
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(175, 0, 0, 0)),
            RequestedTheme = ElementTheme.Dark,
            TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Cycle
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(overlay, Core.AppText.Text("Document preview"));
        overlay.Children.Add(CreatePreviewPanel(overlayMode: true));

        var metadata = new StackPanel { Spacing = 5 };
        metadata.Children.Add(new TextBlock { Text = item.Name, FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("#FFFFFF") });
        var path = new TextBlock { Text = item.Path, TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true, Foreground = Brush("#FFFFFF"), Opacity = .85 };
        ToolTipService.SetToolTip(path, item.Path); metadata.Children.Add(path);
        var size = new TextBlock { Text = Core.AppText.Format("PDF · {0}", item.FileSize), Foreground = Brush("#FFFFFF"), Opacity = .85 };
        metadata.Children.Add(size);
        if (viewModel.IsPendingSave(item)) metadata.Children.Add(new TextBlock
        {
            Text = Core.AppText.Text("Previewing the signed result — not saved yet"), Foreground = Brush("#FFFFFF"), TextWrapping = TextWrapping.Wrap
        });
        var information = new Border
        {
            Child = metadata, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(168, 0, 0, 0)),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Margin = new Thickness(20, 12, 76, 0),
            MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        bool topHeader = viewModel.PreviewInformationLayout == "Top";
        if (topHeader)
        {
            information.HorizontalAlignment = HorizontalAlignment.Stretch;
            information.MaxWidth = double.PositiveInfinity;
            information.CornerRadius = new CornerRadius(0);
            information.Margin = new Thickness(0);
            information.Padding = new Thickness(24, 18, 84, 48);
            information.Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1),
                GradientStops = [new GradientStop { Color = Windows.UI.Color.FromArgb(235, 0, 0, 0), Offset = 0 },
                    new GradientStop { Color = Windows.UI.Color.FromArgb(180, 0, 0, 0), Offset = .6 },
                    new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 1 }]
            };
        }
        overlay.Children.Add(information);
        void FitInformation() { if (!topHeader) information.MaxWidth = Math.Clamp((root.ActualWidth - pageCanvas.Width) / 2 - 40, 180, 620); }
        SizeChangedEventHandler resized = (_, _) => DispatcherQueue.TryEnqueue(FitInformation);
        root.SizeChanged += resized;
        var informationTimer = DispatcherQueue.CreateTimer();
        informationTimer.Interval = TimeSpan.FromSeconds(4);
        bool hoveringInformation = false;
        void HideInformation() { informationTimer.Stop(); hoveringInformation = false; information.Visibility = Visibility.Collapsed; }
        void ShowInformation() { information.Visibility = Visibility.Visible; informationTimer.Stop(); informationTimer.Start(); }
        informationTimer.Tick += (_, _) =>
        {
            if (!hoveringInformation && string.IsNullOrEmpty(path.SelectedText)) HideInformation();
        };
        information.PointerEntered += (_, _) => hoveringInformation = true;
        information.PointerExited += (_, _) => { hoveringInformation = false; informationTimer.Start(); };
        information.PointerWheelChanged += (_, _) => HideInformation();
        previewInteraction = HideInformation;
        togglePreviewInformation = () => { if (information.Visibility == Visibility.Visible) HideInformation(); else ShowInformation(); };
        overlay.AddHandler(UIElement.PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, args) =>
        {
            if (args.GetCurrentPoint(overlay).Position.Y <= 24 && panStart is null) ShowInformation();
        }), handledEventsToo: true);
        var close = IconButton(Symbol.Cancel, Core.AppText.Text("Close preview"), () => { closed.TrySetResult(); return Task.CompletedTask; }, Core.AppText.Text("Close preview (Esc)"));
        close.Width = close.Height = 40;
        close.ClearValue(Control.IsEnabledProperty);
        close.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(200, 24, 24, 24)); close.Foreground = Brush("#FFFFFF");
        close.HorizontalAlignment = HorizontalAlignment.Right; close.VerticalAlignment = VerticalAlignment.Top;
        close.Margin = new Thickness(0, 12, 20, 0); overlay.Children.Add(close);
        var failure = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error, MaxWidth = 620,
            Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        overlay.Children.Add(failure);
        overlay.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Escape) { args.Handled = true; closed.TrySetResult(); }
            else if (args.Key == Windows.System.VirtualKey.I) { args.Handled = true; togglePreviewInformation?.Invoke(); }
            else if (args.Key is Windows.System.VirtualKey.PageDown or Windows.System.VirtualKey.PageUp
                or Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right) HideInformation();
        }), handledEventsToo: true);
        overlay.Loaded += (_, _) => { preview.ChangeView(0, 0, 1, true); close.Focus(FocusState.Programmatic); };
        var escape = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape, ScopeOwner = root };
        escape.Invoked += (_, args) => { args.Handled = true; closed.TrySetResult(); };
        root.KeyboardAccelerators.Add(escape);
        Grid.SetRowSpan(overlay, Math.Max(1, root.RowDefinitions.Count));
        Canvas.SetZIndex(overlay, 100);
        bool navigationEnabled = navigation.IsEnabled;
        navigation.IsEnabled = false;
        root.Children.Add(overlay);
        previewErrorHandler = message => { failure.Message = message; failure.IsOpen = true; };
        var presenter = AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        bool hadBorder = presenter?.HasBorder ?? true, hadTitleBar = presenter?.HasTitleBar ?? true;
        Visibility titleVisibility = applicationTitleBar?.Visibility ?? Visibility.Visible;
        try
        {
            if (applicationTitleBar is not null) applicationTitleBar.Visibility = Visibility.Collapsed;
            presenter?.SetBorderAndTitleBar(hadBorder, false);
            try
            {
                byte[] data = await viewModel.ReadDocumentPreviewAsync(item);
                size.Text = Core.AppText.Format("PDF · {0}", DocumentQueueItem.FormatSize(data.Length));
                if (!closed.Task.IsCompleted)
                {
                    await LoadPreviewAsync(data);
                    FitInformation();
                    ShowInformation();
                }
            }
            catch (Exception error)
            {
                failure.Message = Core.AppText.Format("The document preview could not be loaded: {0}", error.Message);
                failure.IsOpen = true;
            }
            await closed.Task;
        }
        finally
        {
            root.KeyboardAccelerators.Remove(escape);
            informationTimer.Stop(); previewInteraction = null; togglePreviewInformation = null;
            root.SizeChanged -= resized;
            ++previewGeneration;
            await previewGate.WaitAsync();
            try
            {
                DetachPreview(); preview.Margin = new Thickness(0);
                pdf?.Dispose(); pdf = null; documentImage.Source = null;
                root.Children.Remove(overlay);
            }
            finally
            {
                previewGate.Release(); previewErrorHandler = null; documentPreviewOpen = false; navigation.IsEnabled = navigationEnabled;
                presenter?.SetBorderAndTitleBar(hadBorder, hadTitleBar);
                if (applicationTitleBar is not null) { applicationTitleBar.Visibility = titleVisibility; SetTitleBar(applicationTitleBar); }
                ApplyTitleBarTheme(); previousFocus?.Focus(FocusState.Programmatic);
            }
        }
    }
}
