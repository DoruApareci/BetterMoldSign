try
{
if (args is ["--verify-update-package", var package, var version, var digest])
{
    using var verified = BetterMoldSign.Updates.UpdateInstallation.VerifyInstaller(package, digest, BetterMoldSign.Updates.ReleaseClient.ParseVersion(version));
    bool rejected = false;
    try { using var invalid = BetterMoldSign.Updates.UpdateInstallation.VerifyInstaller(package, new string('0', 64), BetterMoldSign.Updates.ReleaseClient.ParseVersion(version)); }
    catch (InvalidDataException) { rejected = true; }
    if (!rejected) throw new InvalidOperationException("An invalid update digest was accepted.");
    rejected = false;
    try { BetterMoldSign.Updates.UpdateInstallation.ValidatePackage(package, new Version(255, 255, 65535)); }
    catch (InvalidDataException) { rejected = true; }
    if (!rejected) throw new InvalidOperationException("An unexpected update version was accepted.");
    Console.WriteLine("Update package identity, digest and version checks passed without installing it.");
    return;
}
if (args is ["--pdf-preview-only"])
{
    await PdfPreviewChecks.Run();
    return;
}
if (args is ["--create-browser-sample"])
{
    BrowserSample.Create();
    return;
}
if (args is ["--live-tsa"])
{
    LiveTimestampChecks.Run();
    return;
}
if (args is ["--live-mpass-contract"])
{
    await MPassEndpointChecks.Run();
    return;
}
XadesChecks.Run();
MPassCompatibilityChecks.Run();
MpassCertificateChecks.Run();
SettingsChecks.Run();
LocalizationChecks.Run();
ProfileDatabaseChecks.Run();
HistoryChecks.Run();
AppearancePresetChecks.Run();
SignatureProfileFieldsChecks.Run();
UpdateChecks.Run();
await UpdateShutdownChecks.Run();
CertificateAdministrationChecks.Run();
TokenPinAdministrationChecks.Run();
SmartCardDiscoveryChecks.Run();
Epass2003ObjectChecks.Run();
Epass2003DiscoveryChecks.Run();
Epass2003AesChecks.Run();
Epass2003RsaChecks.Run();
Epass2003KeyBindingChecks.Run();
Epass2003PinChecks.Run();
Epass2003ProviderChecks.Run();
DistinguishedNameChecks.Run();
CertificateDisplayChecks.Run();
PdfChecks.Run();
DocumentVerificationChecks.Run();
Pkcs11Checks.Run();
Console.WriteLine("PKCS#11 discovery checks passed.");
CombinedConsentChecks.Run();
NativePdfSelectionChecks.Run();
await ServerChecks.Run();
await WinUiWorkflowChecks.Run();
await CertificateAutosaveChecks.Run();
await DocumentQueueChecks.Run();
await TraySettingsChecks.Run();
if (args is ["--core-only"])
{
    Console.WriteLine("All core/server synthetic checks passed. Desktop UI checks were skipped.");
    return;
}
await DesktopChecks.Run();
await PdfPreviewChecks.Run();
PortalSetupChecks.Run();
await ThemeChecks.Run();
Console.WriteLine("All synthetic checks passed. No system certificate store or real signing key was modified.");
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    Environment.ExitCode = 1;
}
finally
{
    // WPF infrastructure can retain a foreground thread even after an early-return check finishes.
    Environment.Exit(Environment.ExitCode);
}
