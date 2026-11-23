using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BetterMoldSign.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace BetterMoldSign.WinUI;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var process = Process.GetCurrentProcess();
        if (!Environment.UserInteractive || process.SessionId == 0)
            return;

        bool background = args.Contains("--background", StringComparer.Ordinal);
        int index = Array.IndexOf(args, "--database");
        string database = Path.GetFullPath(index >= 0 && index + 1 < args.Length ? args[index + 1] : ProfileDatabase.DefaultPath);
        string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(database.ToUpperInvariant())));
        // Local kernel objects are scoped to this interactive session. A show request can wait for XAML startup.
        using var showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\BetterMoldSign.Show.{scope}");
        using var instance = new Mutex(false, $@"Local\BetterMoldSign.Instance.{scope}", out bool primary);
        if (!primary)
        {
            if (!background)
                showRequested.Set();
            return;
        }

        string directory = Path.GetDirectoryName(database)!;
        Directory.CreateDirectory(directory);
        string log = Path.Combine(directory, "startup-error.log");
        AppDomain.CurrentDomain.UnhandledException += (_, error) => File.WriteAllText(log, error.ExceptionObject.ToString());
        RegisteredWaitHandle? showRegistration = null;
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(_ =>
            {
                DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
                var app = new App(background, log);
                showRegistration = ThreadPool.RegisterWaitForSingleObject(showRequested,
                    (_, _) => dispatcher.TryEnqueue(app.ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);
            });
        }
        catch (Exception error) { File.WriteAllText(log, error.ToString()); throw; }
        finally { showRegistration?.Unregister(null); }
    }
}
