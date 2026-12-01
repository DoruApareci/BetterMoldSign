using System.Collections.ObjectModel;
using BetterMoldSign.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private DateTimeOffset? historyStart = new DateTimeOffset(DateTime.Today.AddDays(-30));
    private DateTimeOffset? historyEnd = new DateTimeOffset(DateTime.Today);

    private UIElement HistoryPage()
    {
        var layout = new Grid { RowSpacing = 14 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(Breadcrumbs(("Server", "server"), ("Usage history", "history")));
        var controls = new Grid { ColumnSpacing = 12 };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var from = new CalendarDatePicker { Header = AppText.Text("From date"), Date = historyStart, HorizontalAlignment = HorizontalAlignment.Stretch };
        var through = new CalendarDatePicker { Header = AppText.Text("Through date"), Date = historyEnd, HorizontalAlignment = HorizontalAlignment.Stretch };
        controls.Children.Add(from); Grid.SetColumn(through, 1); controls.Children.Add(through);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Bottom };
        Grid.SetColumn(actions, 2); controls.Children.Add(actions);
        var filterHost = new ContentControl { Content = controls, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Grid.SetRow(filterHost, 1); layout.Children.Add(filterHost);
        var feedback = new InfoBar { IsClosable = false };
        Grid.SetRow(feedback, 2); layout.Children.Add(feedback);
        var entries = new ObservableCollection<UsageHistoryEntry>();
        var list = new ListView { ItemsSource = entries, SelectionMode = ListViewSelectionMode.None, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        list.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><ContentControl HorizontalContentAlignment='Stretch' /></DataTemplate>");
        void PrepareRow(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.ItemContainer.ContentTemplateRoot is not ContentControl host)
            {
                if (!args.InRecycleQueue && args.Phase == 0) args.RegisterUpdateCallback(1, PrepareRow);
                return;
            }
            host.Content = args.InRecycleQueue ? null : args.Item is UsageHistoryEntry entry ? HistoryCard(entry) : null;
            if (!args.InRecycleQueue && args.Item is UsageHistoryEntry item)
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(args.ItemContainer,
                    UsageTitle(item.Kind) + ", " + item.TimeUtc.ToLocalTime().ToString("g") + ", " + item.CertificateName);
        }
        list.ContainerContentChanging += PrepareRow;
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, AppText.Text("Usage history"));
        Grid.SetRow(list, 3); layout.Children.Add(list);
        var footer = new Grid(); footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var count = Text(""); footer.Children.Add(count);
        var more = new Button { Content = AppText.Text("Load more"), Visibility = Visibility.Collapsed }; Grid.SetColumn(more, 1); footer.Children.Add(more);
        Grid.SetRow(footer, 4); layout.Children.Add(footer);
        bool loading = false, attached = true;
        DateTimeOffset? appliedStart = null, appliedEnd = null;
        async Task Load(bool reset)
        {
            if (loading || !attached) return;
            loading = true; filterHost.IsEnabled = false; more.IsEnabled = false;
            try
            {
                if (reset)
                {
                    entries.Clear(); count.Text = ""; more.Visibility = Visibility.Collapsed;
                    historyStart = from.Date; historyEnd = through.Date;
                    appliedStart = from.Date is { } first ? new DateTimeOffset(first.Date).ToUniversalTime() : null;
                    appliedEnd = through.Date is { } last ? new DateTimeOffset(last.Date.AddDays(1)).ToUniversalTime() : null;
                }
                var next = await viewModel.ReadHistoryAsync(appliedStart, appliedEnd, reset ? null : entries.LastOrDefault());
                if (!attached) return;
                foreach (var entry in next.Take(100)) entries.Add(entry);
                count.Text = AppText.Format("{0} activities shown · newest first", entries.Count);
                more.Visibility = next.Count > 100 ? Visibility.Visible : Visibility.Collapsed;
                feedback.Severity = InfoBarSeverity.Informational;
                feedback.Message = AppText.Text("No activity in this date range."); feedback.IsOpen = entries.Count == 0;
            }
            catch (Exception failure)
            {
                if (!attached) return;
                feedback.Message = failure is ArgumentException ? AppText.Text("Choose an end date on or after the start date.")
                    : AppText.Text("Usage history could not be loaded. Try refreshing it.");
                feedback.Severity = InfoBarSeverity.Error; feedback.IsOpen = true;
            }
            finally { loading = false; filterHost.IsEnabled = true; more.IsEnabled = true; }
        }
        more.Click += async (_, _) => await Load(reset: false);
        actions.Children.Add(IconButton(Symbol.Filter, "Apply date filter", () => Load(reset: true)));
        actions.Children.Add(IconButton(Symbol.Clear, "Clear date filter", () => { from.Date = through.Date = null; return Load(reset: true); }));
        actions.Children.Add(IconButton(Symbol.Refresh, "Refresh history", () => Load(reset: true)));
        actions.Children.Add(InfoButton("About usage history", "Authentication entries confirm local signature creation, not successful portal login. History stores metadata only, never documents or PINs. An unconfirmed outcome can mean the server stopped before recording the result."));
        layout.Loaded += async (_, _) => await Load(reset: true);
        layout.Unloaded += (_, _) => attached = false;
        return layout;
    }

    private static string UsageTitle(UsageKind kind) => AppText.Text(kind switch
    {
        UsageKind.Authentication => "Authentication signature", UsageKind.HashSigning => "Digest signing", _ => "Document signing"
    });

    private UIElement HistoryCard(UsageHistoryEntry entry)
    {
        var row = new Grid { ColumnSpacing = 16, Padding = new Thickness(4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new SymbolIcon(entry.Kind == UsageKind.Authentication ? Symbol.Permissions : Symbol.Document)
            { VerticalAlignment = VerticalAlignment.Center });
        var details = new StackPanel { Spacing = 5 };
        details.Children.Add(new TextBlock { Text = UsageTitle(entry.Kind), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        string scope = entry.Scope == "Local application" ? AppText.Text(entry.Scope) : entry.Scope;
        var origin = new TextBlock { Text = scope, TextTrimming = TextTrimming.CharacterEllipsis }; ToolTipService.SetToolTip(origin, scope); details.Children.Add(origin);
        string certificate = entry.CertificateName + " · " + AppText.Text(entry.ProviderName);
        var identity = new TextBlock { Text = certificate, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .78 };
        ToolTipService.SetToolTip(identity, certificate + "\n" + AppText.Text("Issuer: ") + entry.IssuerName + "\nSHA-256: " + entry.CertificateSha256);
        details.Children.Add(identity);
        if (entry.ProfileName is { Length: > 0 } name)
            details.Children.Add(new TextBlock { Text = AppText.Format("Appearance profile: {0}", name), TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .78 });
        Grid.SetColumn(details, 1); row.Children.Add(details);
        var result = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        result.Children.Add(new TextBlock { Text = entry.TimeUtc.ToLocalTime().ToString("g"), Opacity = .78, HorizontalAlignment = HorizontalAlignment.Right });
        string label = AppText.Text(entry.Result switch { UsageResult.Signed => "Signature created", UsageResult.Canceled => "Canceled", UsageResult.Failed => "Failed", _ => "Outcome unconfirmed" });
        var badge = new Border { Child = new TextBlock { Text = label }, Padding = new Thickness(9, 4, 9, 4), CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Right, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(24, 128, 128, 128)) };
        result.Children.Add(badge); Grid.SetColumn(result, 2); row.Children.Add(result);
        var card = Card(row); card.Padding = new Thickness(16); card.Margin = new Thickness(0, 0, 0, 8);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, UsageTitle(entry.Kind) + ", " + scope + ", " + entry.CertificateName + ", " + label);
        return card;
    }
}
