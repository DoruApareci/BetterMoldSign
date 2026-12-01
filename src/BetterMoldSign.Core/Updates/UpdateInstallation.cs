using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BetterMoldSign.Updates;

public sealed record InstallUpdateJob(int ParentProcessId, long ParentStartedUtcTicks, string InstallerPath,
    string TargetVersion, string Sha256, string DatabasePath, bool ResumeServer);

[SupportedOSPlatform("windows")]
public static class UpdateInstallation
{
    public const string UpgradeCode = "{8B7D3759-05B4-4E9B-BAD6-B9E41BA7EF0B}";
    public const string ApplicationName = "BetterMoldSign.WinUI.exe";
    public const string HelperName = "BetterMoldSign.Updater.exe";
    public static string UpdatesDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterMoldSign", "updates");

    public static (string Directory, Version Version)? Installed()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\BetterMoldSign\Installer");
        if (key?.GetValue("InstallDirectory") is not string directory || !Path.IsPathFullyQualified(directory)
            || key.GetValue("InstalledVersion") is not string version) return null;
        try { return (NormalizeDirectory(directory), ReleaseClient.ParseVersion(version)); }
        catch (Exception failure) when (failure is ArgumentException or InvalidDataException) { return null; }
    }

    public static string NormalizeDirectory(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static bool ContainsPath(string directory, string path) => Path.GetFullPath(path).StartsWith(
        NormalizeDirectory(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static ProcessStartInfo InstallerCommand(string installerPath, string logDirectory, string installDirectory)
    {
        bool setup = Path.GetExtension(installerPath).Equals(".exe", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(setup ? installerPath : Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = false };
        if (setup)
        {
            foreach (string argument in new[] { "/install", "/passive", "/norestart", "/log", Path.Combine(logDirectory, "installation.log"), "InstallFolder=" + installDirectory })
                start.ArgumentList.Add(argument);
        }
        else
        {
            // MSI requires PROPERTY="value with spaces" rather than quoting the entire assignment.
            start.Arguments = $"/i {QuoteMsiPath(installerPath)} /passive /norestart /log {QuoteMsiPath(Path.Combine(logDirectory, "installation.log"))} INSTALLFOLDER={QuoteMsiPath(installDirectory)}";
        }
        return start;
    }

    private static string QuoteMsiPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(['"', '\r', '\n', '\0']) >= 0)
            throw new InvalidDataException("The installer path is invalid.");
        return '"' + path + '"';
    }

    public static FileStream VerifyInstaller(string path, string expectedDigest, Version version)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (file.Length is <= 0 or > ReleaseClient.MaximumInstallerBytes
                || expectedDigest.Length != 64 || !expectedDigest.All(char.IsAsciiHexDigit)
                || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(expectedDigest)))
                throw new InvalidDataException("The downloaded installer failed its integrity check.");
            ValidatePackage(path, version);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    public static void ValidatePackage(string path, Version version)
    {
        if (Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            // Identity is defense in depth; VerifyInstaller checks the GitHub release digest before execution.
            var identity = FileVersionInfo.GetVersionInfo(path);
            if (identity.ProductName != "BetterMoldSign" || identity.CompanyName != "BetterMoldSign"
                || identity.ProductMajorPart != version.Major || identity.ProductMinorPart != version.Minor
                || identity.ProductBuildPart != version.Build || identity.ProductPrivatePart != 0
                || identity.OriginalFilename != $"BetterMoldSign-{version.ToString(3)}-win-x64-setup.exe")
                throw new InvalidDataException("The setup is not a compatible BetterMoldSign update.");
            return;
        }
        if (!Path.GetExtension(path).Equals(".msi", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update package type is invalid.");
        Check(MsiOpenDatabaseW(path, 0, out var database));
        using (database)
        {
            if (ReadProperty(database, "ProductName") != "BetterMoldSign"
                || !string.Equals(ReadProperty(database, "UpgradeCode"), UpgradeCode, StringComparison.OrdinalIgnoreCase)
                || ReadProperty(database, "ProductVersion") != version.ToString(3)
                || !string.IsNullOrEmpty(ReadProperty(database, "ALLUSERS"))
                || ReadProperty(database, "MSIRESTARTMANAGERCONTROL") != "DisableShutdown")
                throw new InvalidDataException("The package is not a compatible per-user BetterMoldSign update.");
            Check(MsiGetSummaryInformationW(database, null, 0, out var summary));
            using (summary)
            {
                var text = new StringBuilder(256); uint size = 256;
                Check(MsiSummaryInfoGetPropertyW(summary, 7, out _, out _, 0, text, ref size));
                if (text.ToString().Split(';')[0] != "x64") throw new InvalidDataException("The update package has the wrong architecture.");
            }
        }
    }

    private static string ReadProperty(MsiHandle database, string property)
    {
        Check(MsiDatabaseOpenViewW(database, $"SELECT `Value` FROM `Property` WHERE `Property` = '{property}'", out var view));
        using (view)
        {
            Check(MsiViewExecute(view, 0));
            uint result = MsiViewFetch(view, out var record);
            using (record)
            {
                if (result == 259) return "";
                Check(result);
                var text = new StringBuilder(1024); uint size = 1024;
                Check(MsiRecordGetStringW(record, 1, text, ref size));
                return text.ToString();
            }
        }
    }

    private static void Check(uint result) { if (result != 0) throw new Win32Exception((int)result, "Windows Installer could not validate this update."); }

    private sealed class MsiHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public MsiHandle() : base(true) { }
        protected override bool ReleaseHandle() => MsiCloseHandle(handle) == 0;
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiOpenDatabaseW(string path, nint persist, out MsiHandle database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiDatabaseOpenViewW(MsiHandle database, string query, out MsiHandle view);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewExecute(MsiHandle view, nint record);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewFetch(MsiHandle view, out MsiHandle record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiRecordGetStringW(MsiHandle record, uint field, StringBuilder value, ref uint size);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCloseHandle(nint handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetSummaryInformationW(MsiHandle database, string? path, uint count, out MsiHandle summary);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiSummaryInfoGetPropertyW(MsiHandle summary, uint property, out uint type, out int integer,
        nint fileTime, StringBuilder value, ref uint size);
}
