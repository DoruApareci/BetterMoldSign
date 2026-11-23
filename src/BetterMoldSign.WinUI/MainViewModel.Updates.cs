using System.Diagnostics;
using System.Text.Json;

namespace BetterMoldSign.WinUI;

public sealed partial class MainViewModel
{
    public async Task<(bool Ready, bool ResumeServer)> PrepareForUpdateAsync()
    {
        bool ready = false, resume = false;
        await RunAsync(async () =>
        {
            if (HasUnsavedSignedDocument) throw new InvalidOperationException("Save the signed document before installing an update.");
            Process? host = null;
            try
            {
                using var status = await SendAsync(HttpMethod.Get, "/v1/host/status", TimeSpan.FromSeconds(2));
                resume = status?.IsSuccessStatusCode == true;
                if (resume)
                {
                    using var body = JsonDocument.Parse(await status!.Content.ReadAsStringAsync());
                    if (body.RootElement.TryGetProperty("processId", out var identifier) && identifier.TryGetInt32(out int pid) && pid > 0)
                    {
                        try
                        {
                            host = Process.GetProcessById(pid);
                            string expected = Path.Combine(AppContext.BaseDirectory, "server", "BetterMoldSign.Server.exe");
                            if (!string.Equals(host.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase)) { host.Dispose(); host = null; }
                        }
                        catch (ArgumentException) { host?.Dispose(); host = null; }
                    }
                    await StopCoreAsync();
                }
                if (host is not null) await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                ready = true;
            }
            finally { host?.Dispose(); }
        });
        return (ready, resume);
    }
}
