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

        var options = Stack();
        options.Children.Add(DocumentDropTarget(empty: false));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        actions.Children.Add(Button("Sign documents", () => { documentMode = "sign"; RebuildDocumentPage(); return Task.CompletedTask; }));
        actions.Children.Add(Button("Verify documents", async () => { documentMode = "verify"; RebuildDocumentPage(); await viewModel.VerifyDocumentsAsync(); }));
        var count = Text($"{viewModel.Documents.Count} document(s) · drag to change signing order");
        options.Children.Add(actions); options.Children.Add(count);
        if (documentMode == "sign")
        {
            var pickers = new Grid { ColumnSpacing = 12 };
            pickers.ColumnDefinitions.Add(new ColumnDefinition()); pickers.ColumnDefinitions.Add(new ColumnDefinition());
            var certificates = new ComboBox { Header = "Signing certificate", ItemsSource = viewModel.SigningCertificates,
                DisplayMemberPath = nameof(CertificateItem.DisplayName), HorizontalAlignment = HorizontalAlignment.Stretch };
            Bind(certificates, ComboBox.SelectedItemProperty, nameof(viewModel.SelectedCertificate));
            Bind(certificates, Control.IsEnabledProperty, nameof(viewModel.CanAct), BindingMode.OneWay);
            pickers.Children.Add(certificates);
            var profiles = ProfilePicker(); Grid.SetColumn(profiles, 1); pickers.Children.Add(profiles);
            options.Children.Add(pickers);
            if (viewModel.SigningCertificates.Count == 0)
                options.Children.Add(Text("Enable a signing certificate in App configuration → Certificates."));
            var sign = Button("Review and sign in order", async () => await viewModel.SignDocumentsAsync(ChooseSignedDestinationAsync));
            sign.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            options.Children.Add(sign);
        }
        var progress = BoundText(nameof(viewModel.DocumentProgress)); options.Children.Add(progress);
        Grid.SetRow(options, 1); layout.Children.Add(options);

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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, "Documents in signing order");
        list.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue) { args.ItemContainer.Content = null; return; }
            if (args.Item is not DocumentQueueItem item) return;
            args.ItemContainer.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            args.ItemContainer.Content = DocumentCard(item);
            args.Handled = true;
        };
        ConfigureDocumentDrop(list);
        Grid.SetRow(list, 2); layout.Children.Add(list);
        System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, _) =>
        {
            count.Text = $"{viewModel.Documents.Count} document(s) · drag to change signing order";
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
        labels.Children.Add(new TextBlock { Text = empty ? "Choose or drop PDF files here" : "Drop more PDF files here", FontSize = empty ? 22 : 16, TextWrapping = TextWrapping.Wrap });
        labels.Children.Add(Text("PDF · up to 10 MiB per document")); content.Children.Add(labels);
        var choose = Button(empty ? "Choose files…" : "Add files…", OpenDocumentAsync);
        choose.HorizontalAlignment = empty ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        choose.VerticalAlignment = VerticalAlignment.Center; content.Children.Add(choose);
        var drop = Card(content); drop.Padding = new Thickness(empty ? 32 : 16); drop.AllowDrop = true;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(drop, "Drop PDF documents here");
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
        var order = IconButton(Symbol.More, "Document order", () => Task.CompletedTask);
        var menu = new MenuFlyout();
        var earlier = new MenuFlyoutItem { Text = "Move earlier" }; earlier.Click += (_, _) => viewModel.MoveDocument(item, -1);
        var later = new MenuFlyoutItem { Text = "Move later" }; later.Click += (_, _) => viewModel.MoveDocument(item, 1);
        menu.Items.Add(earlier); menu.Items.Add(later); order.Flyout = menu; actions.Children.Add(order);
        actions.Children.Add(IconButton(Symbol.Delete, "Remove document from list", () => RemoveDocumentAsync(item)));
        Grid.SetColumn(actions, 2); header.Children.Add(actions); body.Children.Add(header);
        var results = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(results);
        void Refresh()
        {
            save.Visibility = item.State == DocumentWorkState.AwaitingSave ? Visibility.Visible : Visibility.Collapsed;
            earlier.IsEnabled = viewModel.CanAct && item.Position > 1;
            later.IsEnabled = viewModel.CanAct && item.Position < viewModel.Documents.Count;
            results.Content = item.Report is null ? null : VerificationResult(item.Report, item.VerificationSummary);
        }
        PropertyChangedEventHandler changed = (_, args) =>
        {
            if (args.PropertyName is nameof(DocumentQueueItem.Report) or nameof(DocumentQueueItem.State) or nameof(DocumentQueueItem.Position) or nameof(MainViewModel.IsBusy)) Refresh();
        };
        var card = Card(body); card.Padding = new Thickness(18); card.Margin = new Thickness(0, 0, 0, 10);
        card.Loaded += (_, _) => { item.PropertyChanged += changed; viewModel.PropertyChanged += changed; Refresh(); };
        card.Unloaded += (_, _) => { item.PropertyChanged -= changed; viewModel.PropertyChanged -= changed; };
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
            AddRow("Signer", "Organization", "Signature integrity", "Reported signing time");
            foreach (var signature in report.Signatures)
                AddRow(signature.SignerName, string.IsNullOrEmpty(signature.Organization) ? "—" : signature.Organization,
                    signature.IntegrityValid ? "Verified" : "Failed", signature.SigningTime?.ToLocalTime().ToString("g") ?? "Not provided");
            content.Children.Add(rows);
            content.Children.Add(Text("Integrity only. Certificate trust and revocation are not evaluated; signing times are reported by the document."));
        }
        if (report.Errors.Count > 0 && (report.Signatures.Count > 0 || !report.Parsed))
            content.Children.Add(new Expander { Header = "Verification details", Content = Text(string.Join("\n", report.Errors)),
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
        picker.FileTypeChoices.Add("Signed PDF", new[] { ".pdf" }); InitializePicker(picker);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private async Task RemoveDocumentAsync(DocumentQueueItem item)
    {
        if (viewModel.IsBusy) return;
        if (item.State == DocumentWorkState.AwaitingSave)
        {
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "Discard unsaved signed document?", Content = item.Name,
                PrimaryButtonText = "Discard and remove", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        viewModel.RemoveDocument(item, discardUnsaved: true);
    }

    private async Task ShowDocumentPreviewAsync(DocumentQueueItem item)
    {
        if (documentPreviewOpen || viewModel.IsBusy) return;
        documentPreviewOpen = true;
        try
        {
            var snapshot = await viewModel.ReadDocumentPreviewAsync(item);
            var content = new Grid { Width = Math.Max(320, Math.Min(1000, root.ActualWidth - 130)),
                Height = Math.Max(240, Math.Min(680, root.ActualHeight - 220)), RowSpacing = 12 };
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var metadata = Stack(); metadata.Children.Add(Text(item.Path)); metadata.Children.Add(Text($"PDF · {DocumentQueueItem.FormatSize(snapshot.Data.Length)}"));
            if (viewModel.IsPendingSave(item)) metadata.Children.Add(Text("Previewing the signed result — not saved yet"));
            content.Children.Add(metadata);
            var viewer = CreatePreviewPanel(); Grid.SetRow(viewer, 1); content.Children.Add(viewer);
            var result = new ScrollViewer { Content = VerificationResult(snapshot.Report, item.VerificationSummary), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 170 };
            var details = new Expander { Header = item.VerificationSummary, Content = result,
                MaxHeight = 220, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            Grid.SetRow(details, 2); content.Children.Add(details);
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = item.Name, Content = content, CloseButtonText = "Close", RequestedTheme = root.ActualTheme };
            dialog.Resources["ContentDialogMaxWidth"] = 1150d;
            Task shown = dialog.ShowAsync().AsTask();
            await LoadPreviewAsync(snapshot.Data);
            await shown;
        }
        finally
        {
            DetachPreview(); ++previewGeneration;
            await previewGate.WaitAsync();
            try { pdf?.Dispose(); pdf = null; documentImage.Source = null; }
            finally { previewGate.Release(); documentPreviewOpen = false; }
        }
    }
}
