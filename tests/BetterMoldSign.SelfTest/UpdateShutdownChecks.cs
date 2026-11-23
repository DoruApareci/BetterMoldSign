using System.Net;
using System.Net.Http.Json;
using BetterMoldSign.Core;
using BetterMoldSign.WinUI;

internal static class UpdateShutdownChecks
{
    public static async Task Run()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "update-stop-" + Guid.NewGuid().ToString("N"));
        var database = new ProfileDatabase(Path.Combine(directory, "profile.db"));
        database.SaveSettings(new ServerOptions { HttpPort = 19480, HttpsPort = 0, NativeApiKey = "synthetic-update-key", StartServerOnAppLaunch = false });
        using var handler = new Host();
        using var model = new MainViewModel(Path.Combine(directory, "profile.db"), handler);
        handler.Pending = true;
        var blocked = await model.PrepareForUpdateAsync();
        Check(!blocked.Ready && handler.Running && handler.StopRequests == 1 && model.Error.Length > 0,
            "A pending signing approval did not block the update.");
        handler.Pending = false;
        var ready = await model.PrepareForUpdateAsync();
        Check(ready.Ready && ready.ResumeServer && !handler.Running && handler.StopRequests == 2,
            "Idle server shutdown did not preserve its restart intent.");
        ready = await model.PrepareForUpdateAsync();
        Check(ready.Ready && !ready.ResumeServer && handler.StopRequests == 2,
            "Updating with a stopped server sent an extra shutdown or enabled automatic restart.");
        Check(!database.LoadSettings().StartServerOnAppLaunch, "Update preparation changed saved startup settings.");
        Console.WriteLine("Update shutdown checks passed: native authentication, pending-operation refusal and startup-state preservation.");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Host : HttpMessageHandler
    {
        public bool Pending { get; set; }
        public bool Running { get; private set; } = true;
        public int StopRequests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Check(request.Headers.Authorization?.Parameter == "synthetic-update-key" && !request.Headers.Contains("Origin"), "Update shutdown did not use native controller authentication.");
            var status = HttpStatusCode.OK;
            if (request.RequestUri!.AbsolutePath == "/v1/host/stop" && request.Method == HttpMethod.Post)
            {
                StopRequests++;
                status = Pending ? HttpStatusCode.Conflict : HttpStatusCode.Accepted;
                if (!Pending) Running = false;
            }
            else if (request.RequestUri.AbsolutePath == "/v1/host/status" && request.Method == HttpMethod.Get)
                status = Running ? HttpStatusCode.OK : HttpStatusCode.NotFound;
            else throw new InvalidOperationException("Unexpected update management request.");
            return Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(new { status = "running" }) });
        }
    }
}
