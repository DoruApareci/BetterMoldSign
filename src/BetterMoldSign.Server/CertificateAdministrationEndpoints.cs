using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using BetterMoldSign.Core;
using Microsoft.Data.Sqlite;

namespace BetterMoldSign.Server;

internal static class CertificateAdministrationEndpoints
{
    private const string DeleteCertificate = "delete-installed-certificate";
    private const string ChangeConfiguredPin = "change-token-user-pin";
    private const string ChangeMiddlewarePin = "change-token-user-pin-middleware";

    public static void Map(WebApplication app)
    {
        app.MapPost("/v1/host/certificates/delete", (HttpRequest request, LocalRequestPolicy policy, SigningSessions sessions, CancellationToken token) =>
            Run(request, policy, sessions, DeleteCertificate, token));
        app.MapPost("/v1/host/token/change-pin", (HttpRequest request, LocalRequestPolicy policy, SigningSessions sessions, CancellationToken token) =>
            Run(request, policy, sessions, ChangeConfiguredPin, token));
        app.MapPost("/v1/host/token/change-pin-middleware", (HttpRequest request, LocalRequestPolicy policy, SigningSessions sessions, CancellationToken token) =>
            Run(request, policy, sessions, ChangeMiddlewarePin, token));
    }

    private static async Task<IResult> Run(HttpRequest request, LocalRequestPolicy policy, SigningSessions sessions, string operation, CancellationToken token)
    {
        string? owner = request.Headers.ContainsKey("Origin") ? null : policy.Owner(request);
        if (owner is null) return Results.Unauthorized();
        var selection = await LegacyWire.Read<CertificateModel>(request, token);
        if (operation == ChangeConfiguredPin && selection.ProviderId?.StartsWith("PKCS11:", StringComparison.Ordinal) != true)
            throw new NotSupportedException("PIN changes require a token from an explicitly configured PKCS#11 module.");
        var services = request.HttpContext.RequestServices;
        var catalog = operation == DeleteCertificate ? null : services.GetRequiredService<ICertificateCatalog>();
        bool certificateRemoved = false;
        string id = sessions.Submit(owner, operation, () =>
        {
            token.ThrowIfCancellationRequested();
            if (catalog is null)
            {
                services.GetRequiredService<ProfileDatabase>().RemoveCertificatePreferenceAfter(selection.CertificateId!, () =>
                {
                    WindowsCertificateManagement.Remove(selection, ConfirmRemoval, token);
                    certificateRemoved = true;
                });
            }
            else if (operation == ChangeMiddlewarePin)
            {
                string theme = services.GetService<ProfileDatabase>()?.LoadSettings().ApplicationTheme
                    ?? services.GetRequiredService<ServerOptions>().ApplicationTheme;
                TokenPinAdministration.ChangePin(selection, catalog, theme, token);
            }
            else catalog.ChangePin(selection, token);
            return [];
        });
        try { await sessions.Get(owner, operation, id, token); }
        catch (Exception error) when (certificateRemoved && error is SqliteException or IOException or UnauthorizedAccessException)
        {
            return Results.Ok(new { certificateRemoved = true, preferenceRemoved = false });
        }
        catch (TokenPinChangeException error)
        {
            request.HttpContext.Response.Headers["error"] = error.Message;
            return Results.BadRequest(new { error = error.Message });
        }
        return Results.NoContent();
    }

    private static bool ConfirmRemoval(X509Certificate2 certificate)
    {
        string message = $"Remove this certificate from your Windows Personal store (CurrentUser/My)?\n\n" +
            $"Subject: {certificate.Subject}\nIssuer: {certificate.Issuer}\n" +
            $"SHA-256: {certificate.GetCertHashString(HashAlgorithmName.SHA256)}\n\n" +
            "The private key and any certificate on a USB token are kept.";
        return MessageBox.Show(message, "BetterMoldSign — remove installed certificate", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
