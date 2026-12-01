using System.Security.Cryptography.X509Certificates;
using BetterMoldSign.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private bool windowsCertificatesExpanded;
    private bool hardwareCertificatesExpanded = true;

    private UIElement CertificatePage()
    {
        var layout = new Grid { RowSpacing = 14 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(Breadcrumbs(("App configuration", "app"), ("Signatures", "signature-home"), ("Certificates", "certificates")));
        var toolbar = new Grid { ColumnSpacing = 16 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var search = new TextBox { PlaceholderText = AppText.Text("Search name, issuer or fingerprint"), Text = certificateSearch,
            MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, AppText.Text("Search certificates by name, issuer, SHA-1 or SHA-256"));
        search.HorizontalAlignment = HorizontalAlignment.Left; search.Width = 420;
        toolbar.SizeChanged += (_, args) => search.Width = Math.Max(160, Math.Min(420, args.NewSize.Width - 100));
        toolbar.Children.Add(search);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        actions.Children.Add(IconButton(Symbol.Refresh, "Refresh certificates", async () =>
        {
            await viewModel.RefreshAsync();
            if (currentModule == "certificates") page.Content = CertificatePage();
        }));
        actions.Children.Add(InfoButton("Certificate use", "Changes save immediately. Turning off Use for signing hides and blocks the certificate in signing lists. It does not remove the certificate or its private key. Certificates from several providers share the same preference."));
        Grid.SetColumn(actions, 1); toolbar.Children.Add(actions);
        Grid.SetRow(toolbar, 1); layout.Children.Add(toolbar);
        var count = Text(""); count.Opacity = 0.72; Grid.SetRow(count, 2); layout.Children.Add(count);
        var rows = Stack();
        void Refresh() => FillCertificateGroups(rows, count);
        search.TextChanged += (_, _) => { certificateSearch = search.Text; Refresh(); };
        Refresh();
        var scroll = Scroll(rows); Grid.SetRow(scroll, 3); layout.Children.Add(scroll);
        return layout;
    }

    private void FillCertificateGroups(StackPanel rows, TextBlock count)
    {
        rows.Children.Clear();
        var all = viewModel.Certificates.GroupBy(item => item.Sha256, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => WindowsCertificates.IsDirectTokenProvider(item.Certificate.ProviderId)).ToArray())
            .ToArray();
        var filtered = all.Where(peers => peers.Any(item => item.MatchesSearch(certificateSearch)))
            .OrderBy(peers => peers[0].HeaderName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        int windows = filtered.Count(peers => !WindowsCertificates.IsDirectTokenProvider(peers[0].Certificate.ProviderId));
        count.Text = AppText.Format("{0} certificates found", filtered.Length) + (filtered.Length != all.Length ? AppText.Format(" of {0}", all.Length) : "")
            + AppText.Format(" · {0} Windows · {1} token/card", windows, filtered.Length - windows);
        void AddGroup(string title, bool hardware)
        {
            var body = Stack();
            var group = filtered.Where(peers => WindowsCertificates.IsDirectTokenProvider(peers[0].Certificate.ProviderId) == hardware).ToArray();
            foreach (var peers in group) body.Children.Add(CertificateCard(peers, () => FillCertificateGroups(rows, count)));
            if (group.Length == 0) body.Children.Add(Text(AppText.Text(hardware ? "No token or card certificates match." : "No Windows certificates match.")));
            var expander = new Expander { Header = $"{AppText.Text(title)} ({group.Length})", Content = body,
                IsExpanded = certificateSearch.Length > 0 || (hardware ? hardwareCertificatesExpanded : windowsCertificatesExpanded),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            expander.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) =>
            {
                if (certificateSearch.Length != 0) return;
                if (hardware) hardwareCertificatesExpanded = expander.IsExpanded;
                else windowsCertificatesExpanded = expander.IsExpanded;
            });
            rows.Children.Add(expander);
        }
        AddGroup("Tokens and connected cards", true);
        AddGroup("Windows certificates", false);
    }

    private UIElement CertificateCard(CertificateItem[] peers, Action refresh)
    {
        CertificateItem item = peers[0];
        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(item.Certificate.CertificateBase64!));
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new SymbolIcon(WindowsCertificates.IsDirectTokenProvider(item.Certificate.ProviderId) ? Symbol.Permissions : Symbol.Contact)
            { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) });
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, MinHeight = 44 };
        var name = new TextBlock { Text = item.HeaderName, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(name, item.SubjectName); labels.Children.Add(name);
        string issuer = certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData) ? AppText.Text("Self-issued")
            : item.IssuerName.Length == 0 ? AppText.Text("Issuer unavailable") : AppText.Text("Issued by ") + item.IssuerName;
        var metadata = new TextBlock { Text = $"{issuer} · {AppText.Format("Expires {0}", certificate.NotAfter.ToString("yyyy-MM-dd"))} · {AppText.Text(item.UseForSigning ? "Allowed for signing" : "Not used for signing")}",
            FontSize = 13, Opacity = 0.72, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(metadata, metadata.Text); labels.Children.Add(metadata); Grid.SetColumn(labels, 1); row.Children.Add(labels);
        var menu = new MenuFlyout();
        var use = new ToggleMenuFlyoutItem { Text = AppText.Text("Use for signing"), IsChecked = item.UseForSigning };
        use.Click += async (_, _) =>
        {
            await viewModel.SetCertificateUseAsync(item, use.IsChecked);
            use.IsChecked = item.UseForSigning;
            if (viewModel.Error.Length != 0) ShowError(viewModel.Error);
            refresh();
        };
        menu.Items.Add(use);
        var info = CertificateMenuAction("Certificate information", Symbol.Contact, () => ShowCertificateInformationAsync(peers));
        menu.Items.Add(info);
        var token = peers.FirstOrDefault(peer => peer.CanChangePin);
        var independent = peers.FirstOrDefault(peer => peer.IsIndependentToken);
        if (token is not null || independent is not null)
        {
            string helper = Path.Combine(AppContext.BaseDirectory, "server", "pin-admin-x86");
            bool hasBridge = File.Exists(Path.Combine(helper, "BetterMoldSign.Server.exe")) && File.Exists(Path.Combine(helper, "middleware", "eps2003csp11.dll"));
            bool available = token is not null || hasBridge;
            var changePin = CertificateMenuAction(available ? "Change token PIN…" : "Token PIN maintenance…", Symbol.Permissions, async () =>
            {
                if (!available)
                    await new ContentDialog { XamlRoot = root.XamlRoot, Title = AppText.Text("PIN maintenance is unavailable in this build"),
                        Content = Text(AppText.Text("Your USB token is available for signing. Changing its PIN currently requires the optional ePass PIN maintenance component, which is not included in the GitHub installer. Use a build that includes PIN maintenance, or your token provider's PIN tool. No PIN change was attempted.")),
                        CloseButtonText = AppText.Text("Close"), RequestedTheme = root.ActualTheme }.ShowAsync();
                else if (token is not null) await viewModel.ChangeTokenPinAsync(token);
                else await viewModel.ChangeTokenPinWithMiddlewareAsync(independent!);
            });
            ToolTipService.SetToolTip(changePin, available ? AppText.Text("Change the token's user PIN in the local secure dialog.")
                : AppText.Text("PIN maintenance is unavailable in this build. Independent signing remains available; PIN maintenance needs the optional vendor component."));
            menu.Items.Add(changePin);
        }
        if (peers.FirstOrDefault(peer => peer.CanDeleteFromWindows) is { } installed)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(CertificateMenuAction("Remove from Windows…", Symbol.Delete, () => DeleteCertificateAsync(installed)));
        }
        var more = IconButton(Symbol.More, AppText.Text("More options for ") + item.SubjectName, () => Task.CompletedTask);
        more.Flyout = menu; more.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(more, 2); row.Children.Add(more);
        return Card(row);
    }

    private MenuFlyoutItem CertificateMenuAction(string title, Symbol symbol, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = AppText.Text(title), Icon = new SymbolIcon(symbol) };
        item.Click += async (_, _) => { try { await action(); } catch (Exception failure) { ShowError(failure.Message); } };
        return item;
    }

    private async Task ShowCertificateInformationAsync(CertificateItem[] peers)
    {
        var item = peers[0];
        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(item.Certificate.CertificateBase64!));
        string details = AppText.Format("Name: {0}", item.SubjectName) + "\n" + AppText.Format("Issuer: {0}", item.IssuerName) + "\n"
            + AppText.Format("Valid from: {0}", certificate.NotBefore.ToString("yyyy-MM-dd HH:mm")) + "\n" + AppText.Format("Expires: {0}", certificate.NotAfter.ToString("yyyy-MM-dd HH:mm")) + "\n"
            + AppText.Format("Use for signing: {0}", AppText.Text(item.UseForSigning ? "On" : "Off")) + "\n" + AppText.Format("Sources: {0}", string.Join(", ", peers.Select(peer => peer.Provider).Distinct())) + "\n"
            + AppText.Format("Key access: {0}", item.KeyStatus) + "\n" + AppText.Format("Chain status: {0}", item.TrustStatus) + "\n\n"
            + AppText.Text("SHA-256: ") + item.Sha256 + "\n" + AppText.Text("SHA-1: ") + item.Sha1 + "\n\n"
            + AppText.Text("Subject: ") + item.Certificate.SubjectDN + "\n" + AppText.Text("Issuer DN: ") + item.Certificate.IssuerDN + "\n\n" + item.MpassCompatibility;
        var text = Text(details); text.IsTextSelectionEnabled = true;
        var content = Scroll(text); content.MaxHeight = 500;
        await new ContentDialog { XamlRoot = root.XamlRoot, Title = AppText.Text("Certificate information"), Content = content,
            CloseButtonText = AppText.Text("Close"), DefaultButton = ContentDialogButton.Close, RequestedTheme = root.ActualTheme }.ShowAsync();
    }
}
