using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using BetterMoldSign.Updates;

namespace BetterMoldSign.Updater;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args is not ["--apply-update", _]) return 1;
        return Install(args[1]);
    }

    [SupportedOSPlatform("windows")]
    private static int Install(string jobPath)
    {
        InstallUpdateJob? job = null;
        string? application = null;
        bool restart = false;
        try
        {
            jobPath = Path.GetFullPath(jobPath);
            string directory = Path.GetDirectoryName(jobPath)!;
            if (!UpdateInstallation.ContainsPath(UpdateInstallation.UpdatesDirectory, jobPath)
                || Path.GetFileName(jobPath) != "install-job.json"
                || !string.Equals(UpdateInstallation.NormalizeDirectory(AppContext.BaseDirectory), UpdateInstallation.NormalizeDirectory(Path.Combine(directory, "worker")), StringComparison.OrdinalIgnoreCase)
                || new FileInfo(jobPath).Length is <= 0 or > 16_384)
                throw new InvalidDataException("The update job is invalid.");
            job = JsonSerializer.Deserialize<InstallUpdateJob>(File.ReadAllBytes(jobPath), new JsonSerializerOptions { MaxDepth = 8 })
                ?? throw new InvalidDataException("The update job is missing.");
            var installed = UpdateInstallation.Installed() ?? throw new InvalidDataException("The application is not registered with Windows Installer.");
            var version = ReleaseClient.ParseVersion(job.TargetVersion);
            string expected = Path.Combine(directory, $"BetterMoldSign-{version.ToString(3)}-win-x64.msi");
            if (job.ParentProcessId <= 0 || job.ParentStartedUtcTicks <= 0 || version <= installed.Version
                || !string.Equals(Path.GetFullPath(job.InstallerPath), expected, StringComparison.OrdinalIgnoreCase)
                || !Path.IsPathFullyQualified(job.DatabasePath)) throw new InvalidDataException("The update does not match this installation.");
            application = Path.Combine(installed.Directory, UpdateInstallation.ApplicationName);
            if (!WaitForApplication(job, application)) throw new InvalidOperationException("BetterMoldSign did not close. No update was installed.");
            restart = true;
            using var package = UpdateInstallation.VerifyInstaller(job.InstallerPath, job.Sha256, version);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = false };
            foreach (string argument in new[] { "/i", job.InstallerPath, "/passive", "/norestart", "/log", Path.Combine(directory, "installation.log"), "INSTALLFOLDER=" + installed.Directory })
                start.ArgumentList.Add(argument);
            using var installer = Process.Start(start) ?? throw new InvalidOperationException("Windows Installer did not start.");
            installer.WaitForExit();
            if (installer.ExitCode is 3010 or 1641)
            {
                restart = false;
                Message("Update installed. Restart Windows when convenient to finish it. Windows will not restart automatically.");
                return 0;
            }
            if (installer.ExitCode == 1602) { Message("Update cancelled. BetterMoldSign will reopen."); return 2; }
            if (installer.ExitCode != 0) throw new InvalidOperationException($"Windows Installer did not finish the update (code {installer.ExitCode}).");
            var updated = UpdateInstallation.Installed();
            if (updated is null || updated.Value.Version != version) throw new InvalidOperationException("Windows did not confirm the installed version.");
            return 0;
        }
        catch (Exception)
        {
            Message("The update could not be completed. Your settings were not removed. You can retry from GitHub Releases. See installation.log in the update folder if Windows Installer started.");
            return 1;
        }
        finally
        {
            if (restart && job is not null && application is not null && File.Exists(application))
            {
                var start = new ProcessStartInfo(application) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(application)! };
                start.ArgumentList.Add("--database"); start.ArgumentList.Add(job.DatabasePath);
                if (job.ResumeServer) start.ArgumentList.Add("--resume-server");
                try { Process.Start(start)?.Dispose(); }
                catch (Exception) { Message("Open BetterMoldSign from Start to continue."); }
            }
        }
    }

    private static bool WaitForApplication(InstallUpdateJob job, string executable)
    {
        Process parent;
        try { parent = Process.GetProcessById(job.ParentProcessId); }
        catch (ArgumentException) { return true; }
        using (parent)
        {
            if (parent.StartTime.ToUniversalTime().Ticks != job.ParentStartedUtcTicks
                || !string.Equals(parent.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase)) return false;
            return parent.WaitForExit(30_000);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Message(string message) => MessageBoxW(0, message, "BetterMoldSign update", 0x40);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint window, string text, string caption, uint type);
}
