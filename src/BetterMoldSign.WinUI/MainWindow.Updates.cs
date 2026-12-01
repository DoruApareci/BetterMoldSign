using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using BetterMoldSign.Core;
using BetterMoldSign.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BetterMoldSign.WinUI;

public sealed partial class MainWindow
{
    private bool checkingForUpdates;
    private readonly CancellationTokenSource updateLifetime = new();
    private static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    private async Task CheckForUpdatesAsync(bool manual = false)
    {
        if (checkingForUpdates || exiting) return;
        checkingForUpdates = true;
        try
        {
            using var client = ReleaseClient.CreateHttpClient();
            var releases = new ReleaseClient(client);
            AppRelease? release;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                release = await releases.FindUpdateAsync(CurrentVersion, timeout.Token);
            }
            if (exiting) return;
            if (release is null)
            {
                if (manual) await UpdateMessageAsync("No update available", AppText.Format("You are running BetterMoldSign {0}. No newer stable release is available.", CurrentVersion.ToString(3)));
                return;
            }
            var installed = UpdateInstallation.Installed();
            bool managed = installed is not null && string.Equals(installed.Value.Directory,
                UpdateInstallation.NormalizeDirectory(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase)
                && installed.Value.Version == new Version(CurrentVersion.Major, CurrentVersion.Minor, CurrentVersion.Build);
            string primary = managed ? "Download and install" : "Open GitHub Releases";
            var choice = await UpdateMessageAsync("Update available", AppText.Format("BetterMoldSign {0} is available.", release.Version.ToString(3))
                + (managed ? "\n\n" + AppText.Text("After download, the app and server will close for installation, then reopen. Your settings stay in place.") : "\n\n" + AppText.Text("Download the installer from GitHub to update this copy.")), primary);
            if (choice != ContentDialogResult.Primary) return;
            if (!managed) { OpenReleases(); return; }
            await InstallReleaseAsync(releases, release);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (manual && !exiting)
            {
                try
                {
                    if (await UpdateMessageAsync("Updates unavailable", AppText.Text("GitHub releases could not be checked. The repository may be private or the connection unavailable. You can open Releases in your browser."), "Open GitHub Releases") == ContentDialogResult.Primary)
                        OpenReleases();
                }
                catch (Exception) { }
            }
        }
        finally { checkingForUpdates = false; }
    }

    private async Task InstallReleaseAsync(ReleaseClient releases, AppRelease release)
    {
        if (viewModel.HasUnsavedSignedDocument)
        {
            await UpdateMessageAsync("Save your document first", AppText.Text("Save the signed PDF before installing the update."));
            return;
        }
        bool resumeAfterFailure = false;
        string directory = Path.Combine(UpdateInstallation.UpdatesDirectory, release.Version.ToString(3), Guid.NewGuid().ToString("N"));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        cancel.CancelAfter(TimeSpan.FromMinutes(10));
        var progress = new ContentDialog
        {
            XamlRoot = root.XamlRoot, Title = AppText.Text("Downloading update"), CloseButtonText = AppText.Text("Cancel"),
            Content = new ProgressRing { IsActive = true, Width = 40, Height = 40 }
        };
        bool downloadFinished = false;
        progress.Closed += (_, _) => { if (!downloadFinished) cancel.Cancel(); };
        var shown = progress.ShowAsync().AsTask();
        string installer;
        try
        {
            installer = await releases.DownloadAsync(release, directory, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            downloadFinished = true;
        }
        finally { progress.Hide(); await shown; }
        try
        {
            // Keep the verified installer immutable until the external worker has started.
            using var package = await Task.Run(() => UpdateInstallation.VerifyInstaller(installer, release.Sha256, release.Version));
            string source = Path.Combine(AppContext.BaseDirectory, "update-host");
            string worker = Path.Combine(directory, "worker");
            if (!File.Exists(Path.Combine(source, UpdateInstallation.HelperName))) throw new FileNotFoundException(AppText.Text("The updater component is missing."));
            await Task.Run(() =>
            {
                foreach (string file in Directory.EnumerateFiles(source, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    string target = Path.Combine(worker, Path.GetRelativePath(source, file));
                    if (!UpdateInstallation.ContainsPath(worker, target)) throw new InvalidDataException(AppText.Text("The updater path is invalid."));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(file, target);
                }
            });
            var state = await viewModel.PrepareForUpdateAsync();
            if (!state.Ready)
            {
                await UpdateMessageAsync("Update postponed", AppText.Text("The server could not close safely. Finish or cancel any signing or PIN operation, then retry.") + "\n\n" + viewModel.Error);
                return;
            }
            resumeAfterFailure = state.ResumeServer;
            using var current = Process.GetCurrentProcess();
            var job = new InstallUpdateJob(current.Id, current.StartTime.ToUniversalTime().Ticks, installer, release.Version.ToString(3),
                release.Sha256, viewModel.DatabasePath, state.ResumeServer);
            string jobPath = Path.Combine(directory, "install-job.json");
            await File.WriteAllBytesAsync(jobPath, JsonSerializer.SerializeToUtf8Bytes(job));
            var start = new ProcessStartInfo(Path.Combine(worker, UpdateInstallation.HelperName)) { UseShellExecute = false, WorkingDirectory = worker };
            start.ArgumentList.Add("--apply-update"); start.ArgumentList.Add(jobPath);
            await previewGate.WaitAsync();
            try
            {
                using var updater = Process.Start(start) ?? throw new InvalidOperationException(AppText.Text("The updater did not start."));
                timer.Stop(); exiting = true; Close(); Application.Current.Exit();
            }
            finally { previewGate.Release(); }
        }
        catch (Exception)
        {
            if (resumeAfterFailure && !exiting) await viewModel.SetServerEnabledAsync(true);
            await UpdateMessageAsync("Update not installed", AppText.Text("The installer or updater could not be prepared. Your installed version is still available. Retry later or use GitHub Releases."));
        }
    }

    private async Task<ContentDialogResult> UpdateMessageAsync(string title, string message, string? primary = null)
    {
        if (root.XamlRoot is null)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler handler = (_, _) => loaded.TrySetResult();
            root.Loaded += handler;
            try { ShowWindow(); await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { root.Loaded -= handler; }
        }
        else ShowWindow();
        var dialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot, Title = AppText.Text(title), Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
            CloseButtonText = primary is null ? AppText.Text("Close") : AppText.Text("Later"), DefaultButton = ContentDialogButton.Close
        };
        if (primary is not null) dialog.PrimaryButtonText = AppText.Text(primary);
        return await dialog.ShowAsync();
    }

    private static void OpenReleases() => Process.Start(new ProcessStartInfo(ReleaseClient.ReleasesUri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
}
