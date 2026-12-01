using System.Net;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

public static class ServerApplication
{
    public static CertificateDiscoveryResult DiscoverCertificates(IServiceProvider services, CancellationToken cancellationToken = default, bool includeDisabled = false, bool passive = false)
    {
        var catalog = services.GetRequiredService<ICertificateCatalog>();
        var options = services.GetRequiredService<ServerOptions>();
        var certificates = passive
            ? includeDisabled ? catalog.EnumeratePassiveAll(cancellationToken) : catalog.EnumeratePassive(cancellationToken)
            : includeDisabled ? catalog.EnumerateAll(cancellationToken) : catalog.Enumerate(false, false, cancellationToken);
        return new CertificateDiscoveryResult(certificates,
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            options.Pkcs11Modules.Length, catalog.DiscoveryErrors);
    }

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
        string? settings = builder.Configuration["settings"];
        if (!string.IsNullOrEmpty(settings))
        {
            if (!Path.IsPathFullyQualified(settings)) throw new ArgumentException("The settings file path must be absolute.");
            builder.Configuration.AddJsonFile(settings, optional: false, reloadOnChange: false)
                .AddEnvironmentVariables().AddCommandLine(args);
        }
        var options = new ServerOptions();
        builder.Configuration.GetSection("Signing").Bind(options);
        string? databasePath = builder.Configuration["database"];
        if (!string.IsNullOrWhiteSpace(databasePath))
        {
            if (!Path.IsPathFullyQualified(databasePath) || !File.Exists(databasePath)) throw new ArgumentException("An existing absolute profile database path is required.");
            var profile = new ProfileDatabase(databasePath);
            options = profile.LoadSettings();
            builder.Services.AddSingleton(profile);
        }
        options.PdfSignatureAppearance ??= new();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<LocalRequestPolicy>();
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddHttpClient("timestamp", client => client.Timeout = TimeSpan.FromSeconds(20));
        builder.Services.AddSingleton<ISigningConsent, ConsentBroker>();
        builder.Services.AddSingleton<ICertificateCatalog, CertificateCatalog>();
        builder.Services.AddSingleton<SigningSessions>();
        builder.Services.AddSingleton<SigningUsageHistory>();
        builder.Services.AddHostedService(s => s.GetRequiredService<SigningSessions>());
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestBodySize = ServerOptions.MaximumRequestBytes;
            server.Limits.MaxConcurrentConnections = 32;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            if (options.HttpPort is < 0 or > 65535 || options.HttpsPort is < 0 or > 65535) throw new InvalidOperationException("Invalid listener port.");
            if (options.HttpPort != 0) server.Listen(IPAddress.Loopback, options.HttpPort);
            if (!string.IsNullOrEmpty(options.TlsCertificatePath))
            {
                if (options.HttpsPort == 0) throw new InvalidOperationException("HTTPS port must be enabled with a TLS certificate.");
                server.Listen(IPAddress.Loopback, options.HttpsPort, listen => listen.UseHttps(options.TlsCertificatePath, options.TlsCertificatePassword));
            }
            if (options.HttpPort == 0 && string.IsNullOrEmpty(options.TlsCertificatePath)) throw new InvalidOperationException("Configure at least one loopback listener.");
        });
        configure?.Invoke(builder);
        options.Validate();
        var app = builder.Build();
        var policy = app.Services.GetRequiredService<LocalRequestPolicy>();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (!policy.IsLocal(context)) { context.Response.StatusCode = 403; return; }
            string origin = context.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !policy.IsAllowedOrigin(origin)) { await Error(context, 401, "Web site not authorized"); return; }
            if (origin.Length > 0)
            {
                context.Response.Headers.AccessControlAllowOrigin = origin;
                context.Response.Headers.Vary = "Origin";
                context.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
                context.Response.Headers.AccessControlAllowHeaders = "Origin, x-requested-with, content-type, accept, authorization, moldSign";
                context.Response.Headers.AccessControlExposeHeaders = "error, Location, sessionId";
                context.Response.Headers.AccessControlMaxAge = "600";
                if (context.Request.Headers["Access-Control-Request-Private-Network"] == "true") context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
            }
            if (HttpMethods.IsOptions(context.Request.Method)) { context.Response.StatusCode = 200; return; }
            if (context.Request.Path != "/hello" && policy.Owner(context.Request) is null) { await Error(context, 401, "Web site not authorized"); return; }
            try { await next(context); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (Exception error) when (!context.Response.HasStarted)
            {
                (int status, string message) = error switch
                {
                    SessionCapacityException => (429, "Signing queue full. Retrieve completed results or retry after expiry."),
                    SessionStoppingException => (503, "The signing server is stopping. Start it again before submitting new work."),
                    NotSupportedException => (501, error.Message),
                    OperationCanceledException => (400, "Operation cancelled."),
                    Epass2003PinException pin => (400, pin.Message),
                    CryptographicException => (400, "Cryptographic operation failed. Check certificate, device, and PIN."),
                    ArgumentException or FormatException or JsonException or XmlException => (400, "Invalid API usage"),
                    BadHttpRequestException bad => (bad.StatusCode, "Invalid request"),
                    _ => (500, "Operation failed")
                };
                // Provider errors can contain personal information; log only their type.
                app.Logger.LogWarning("Request failed with status {Status} and type {Type}", status, error.GetType().Name);
                await Error(context, status, message);
            }
        });
        ServerEndpoints.Map(app);
        CertificateAdministrationEndpoints.Map(app);
        if (string.IsNullOrEmpty(options.TlsCertificatePath)) app.Logger.LogWarning("HTTPS is not configured. Browser integrations require a trusted localhost.cts.md TLS certificate.");
        return app;
    }

    private static async Task Error(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.Headers["error"] = message;
        await context.Response.WriteAsJsonAsync(new { error = message });
    }
}
