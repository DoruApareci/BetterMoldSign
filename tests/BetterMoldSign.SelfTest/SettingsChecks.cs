using BetterMoldSign.Core;

internal static class SettingsChecks
{
    public static void Run()
    {
        new ServerOptions().Validate();
        new ServerOptions { ApplicationTheme = "Dark" }.Validate();
        new ServerOptions { ApplicationTheme = "Light" }.Validate();
        ExpectInvalid(new ServerOptions { ApplicationTheme = "Unknown" });
        new ServerOptions { TimestampUrl = "" }.Validate();
        ExpectInvalid(new ServerOptions { HttpPort = -1 });
        ExpectInvalid(new ServerOptions { HttpPort = 0 });
        ExpectInvalid(new ServerOptions { HttpsPort = 65536 });
        ExpectInvalid(new ServerOptions { TimestampUrl = "file:///local" });
        ExpectInvalid(new ServerOptions { Pkcs11Modules = ["relative.dll"] });
        ExpectInvalid(new ServerOptions { NativeApiKey = "key\r\nInjected: value" });
        ExpectInvalid(new ServerOptions { TlsCertificatePath = "missing.pfx" });
        if (!new ServerOptions().StartServerOnAppLaunch || ServerOptions.LegacyPortalOrigins.Count != 8)
            throw new InvalidOperationException("Startup/portal defaults are incomplete.");
        foreach (string origin in new[] { "http://mpass.dev.egov.md", "https://*.egov.md", "https://mpass.dev.egov.md/path", "https://user@mpass.dev.egov.md", "https://mpass.dev.egov.md?x=1", "https://mpass.dev.egov.md#fragment" })
            ExpectInvalid(new ServerOptions { AllowedOrigins = [origin] });
        new ServerOptions { AllowedOrigins = ["https://custom.invalid"] }.Validate();
        var appearance = new PdfSignatureAppearanceOptions();
        appearance.Validate();
        appearance.Width = double.NaN;
        ExpectInvalid(new ServerOptions { PdfSignatureAppearance = appearance });
        appearance = new PdfSignatureAppearanceOptions { X = 0.9, Width = 0.2 };
        ExpectInvalid(new ServerOptions { PdfSignatureAppearance = appearance });
        appearance = new PdfSignatureAppearanceOptions { TextColor = "#nothex" };
        ExpectInvalid(new ServerOptions { PdfSignatureAppearance = appearance });
        appearance = new PdfSignatureAppearanceOptions { Enabled = false, LogoImagePath = "deleted.png" };
        appearance.Validate();
        Console.WriteLine("Settings checks passed: invalid listeners, URLs, modules, header injection, and PDF appearance rejected before apply.");
    }

    private static void ExpectInvalid(ServerOptions options)
    {
        try { options.Validate(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Invalid settings were accepted.");
    }
}
