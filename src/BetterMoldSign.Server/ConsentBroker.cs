using BetterMoldSign.Core;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterMoldSign.Server;

public interface ISigningConsent
{
    SigningApproval ApprovePdfSelection(string requester, IReadOnlyList<PdfSigningCertificateChoice> certificates, byte[] data,
        PdfSignatureAppearanceOptions defaults) => throw new NotSupportedException(AppText.Text("Certificate selection requires the updated local signing window."));
    bool Confirm(string requester, X509Certificate2 certificate, byte[] data, string operation) => throw new NotSupportedException(AppText.Text("Local signing approval is unavailable."));
    PdfSigningConsentResult ConfirmPdf(string requester, X509Certificate2 certificate, byte[] data, PdfSignatureAppearanceOptions defaults) =>
        new(Confirm(requester, certificate, data, AppText.Text("PDF document signing")), defaults.Copy());
    SigningApproval ApproveSigning(string requester, X509Certificate2 certificate, byte[] data, string operation,
        bool requiresPin, PdfSignatureAppearanceOptions? defaults)
    {
        if (requiresPin) throw new NotSupportedException(AppText.Text("Combined local PIN approval is unavailable."));
        if (defaults is null)
        {
            if (!Confirm(requester, certificate, data, operation)) throw new OperationCanceledException();
            return new SigningApproval(null, null);
        }
        var result = ConfirmPdf(requester, certificate, data, defaults);
        if (!result.Approved) throw new OperationCanceledException();
        return new SigningApproval(null, result.Appearance);
    }
    (byte[] Current, byte[] Replacement) RequestPinChange(X509Certificate2 certificate, string module) =>
        throw new NotSupportedException(AppText.Text("Local PIN change approval is unavailable."));
}

public sealed record PdfSigningConsentResult(bool Approved, PdfSignatureAppearanceOptions Appearance);

public sealed class SigningApproval(byte[]? pin, PdfSignatureAppearanceOptions? appearance) : IDisposable
{
    private byte[]? secret = pin;
    private int consumed;
    public PdfSignatureAppearanceOptions? Appearance { get; } = appearance;
    public CertificateModel? Certificate { get; init; }
    public string? AppearanceProfileName { get; init; }

    internal byte[] TakePin(string tokenLabel)
    {
        if (Interlocked.Exchange(ref consumed, 1) != 0 || secret is not { Length: > 0 } bytes)
            throw new OperationCanceledException("This operation has no further PIN authorization.");
        return bytes;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref secret, null) is { } bytes) CryptographicOperations.ZeroMemory(bytes);
    }
}

public sealed partial class ConsentBroker : ISigningConsent, IDisposable
{
    private readonly ServerOptions options;
    private readonly ProfileDatabase? profile;
    private string ApplicationTheme => profile?.LoadSettings().ApplicationTheme ?? options.ApplicationTheme;
    private string ApplicationLanguage => profile?.LoadSettings().ApplicationLanguage ?? options.ApplicationLanguage;
    private readonly Thread thread;
    private readonly Dispatcher dispatcher;

    public ConsentBroker(ServerOptions options, ProfileDatabase? profile = null)
    {
        this.options = options;
        this.profile = profile;
        ApplyApplicationLanguage();
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Signing consent" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public SigningApproval ApproveSigning(string requester, X509Certificate2 certificate, byte[] data, string operation,
        bool requiresPin, PdfSignatureAppearanceOptions? defaults) => dispatcher.Invoke(() =>
    {
        ApplyApplicationLanguage();
        if (defaults is not null)
        {
            var pdf = new PdfSigningApprovalWindow(requester.StartsWith("native:", StringComparison.Ordinal) ? AppText.Text("Local application") : requester,
                certificate, data, defaults, ApplicationTheme, requiresPin, profile?.GetSignatureProfiles()) { Topmost = true };
            try
            {
                if (pdf.ShowDialog() != true) throw new OperationCanceledException();
                var appearance = pdf.Appearance.Copy();
                return new SigningApproval(requiresPin ? ReadPin(pdf.TokenPin) : null, appearance) { AppearanceProfileName = pdf.AppearanceProfileName };
            }
            finally { pdf.TokenPin.Clear(); }
        }
        var model = new SigningConsentViewModel(requester.StartsWith("native:", StringComparison.Ordinal) ? AppText.Text("Local application") : requester,
            $"{certificate.GetNameInfo(X509NameType.SimpleName, false)}\n{AppText.Text("Issuer: ")}{certificate.GetNameInfo(X509NameType.SimpleName, true)}\n{AppText.Text("Expires: ")}{certificate.NotAfter:yyyy-MM-dd}\n{AppText.Text("Certificate ID: ")}{certificate.GetCertHashString(HashAlgorithmName.SHA256)}",
            operation, data.Length, Convert.ToHexString(SHA256.HashData(data)));
        var window = new Window
        {
            Title = AppText.Text("BetterMoldSign — approve signature"), Width = 600, SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize, Topmost = true
        };
        SigningWindowTheme.Apply(window, ApplicationTheme);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = model.Message, TextWrapping = TextWrapping.Wrap });
        var password = new PasswordBox { MaxLength = 128, Margin = new Thickness(0, 4, 0, 0) };
        if (requiresPin)
        {
            panel.Children.Add(new Label { Content = AppText.Text("_Token PIN"), Target = password, Margin = new Thickness(0, 12, 0, 0) });
            panel.Children.Add(password);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = AppText.Text("Cancel"), IsCancel = true, IsDefault = !requiresPin, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var approve = new Button { Content = AppText.Text("Approve and sign"), IsDefault = requiresPin, MinWidth = 130 };
        if (requiresPin)
        {
            approve.IsEnabled = false;
            password.PasswordChanged += (_, _) => { using var value = password.SecurePassword; approve.IsEnabled = value.Length > 0; };
        }
        approve.Click += (_, _) => window.DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(approve); panel.Children.Add(buttons);
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        try
        {
            if (window.ShowDialog() != true) throw new OperationCanceledException();
            return new SigningApproval(requiresPin ? ReadPin(password) : null, null);
        }
        finally { password.Clear(); }
    });

    public SigningApproval ApprovePdfSelection(string requester, IReadOnlyList<PdfSigningCertificateChoice> certificates,
        byte[] data, PdfSignatureAppearanceOptions defaults) => dispatcher.Invoke(() =>
    {
        ApplyApplicationLanguage();
        var initial = certificates.First();
        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(initial.Certificate.CertificateBase64!));
        var window = new PdfSigningApprovalWindow(AppText.Text("Local application"), certificate, data, defaults, ApplicationTheme,
            initial.RequiresPin, profile?.GetSignatureProfiles(), certificates) { Topmost = true };
        try
        {
            if (window.ShowDialog() != true) throw new OperationCanceledException();
            var selected = window.SelectedCertificate ?? throw new OperationCanceledException(AppText.Text("Select a signing certificate."));
            return new SigningApproval(selected.RequiresPin ? ReadPin(window.TokenPin) : null, window.Appearance.Copy()) { Certificate = selected.Certificate, AppearanceProfileName = window.AppearanceProfileName };
        }
        finally { window.TokenPin.Clear(); }
    });

    private static byte[] ReadPin(PasswordBox password)
    {
        using var secure = password.SecurePassword;
        nint pointer = Marshal.SecureStringToGlobalAllocUnicode(secure);
        char[] characters = new char[secure.Length];
        try { Marshal.Copy(pointer, characters, 0, characters.Length); return Encoding.UTF8.GetBytes(characters); }
        finally { Array.Clear(characters); Marshal.ZeroFreeGlobalAllocUnicode(pointer); password.Clear(); }
    }

    public void Dispose() { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); thread.Join(TimeSpan.FromSeconds(2)); }

    internal void ApplyApplicationLanguage() => AppText.SetLanguage(ApplicationLanguage);
}

internal static class SigningWindowTheme
{
    public static void Apply(Window window, string preference)
    {
#pragma warning disable WPF0001 // WPF's built-in Fluent theme API is marked experimental in .NET 11.
        window.ThemeMode = preference switch
        {
            "Light" => ThemeMode.Light,
            "Dark" => ThemeMode.Dark,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001
        window.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
    }
}

public sealed record SigningConsentViewModel(string Requester, string Certificate, string Operation, int Size, string Sha256)
{
    public string Message => $"{Requester} {AppText.Text("requests")} {AppText.Text(Operation)}.\n\n{AppText.Text("Certificate: ")}{Certificate}\n{AppText.Text("Size: ")}{Size:N0}{AppText.Text(" bytes")}\n{AppText.Text("SHA-256: ")}{Sha256}\n\n{AppText.Text("Approve this specific operation?")}";
}
