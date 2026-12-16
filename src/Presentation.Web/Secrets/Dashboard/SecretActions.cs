// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Secrets.Dashboard;

using System.Security.Cryptography;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using IResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Executes only explicitly authorized operations against the host's selected Secrets service.</summary>
/// <example><code>secrets.WithDashboard(d => d.WithManagementPolicy("ManageSecrets"));</code></example>
public static class SecretActions
{
    internal static readonly IntegrationRoute[] Routes =
    [
        new("secrets", "display"), new("secrets", "refresh"), new("secrets", "invalidate"),
        new("secrets", "invalidate-all", Confirm: true, Host: true), new("secrets", "create"),
        new("secrets", "replace", Confirm: true), new("secrets", "enable"), new("secrets", "disable", Confirm: true),
        new("secrets", "delete", Confirm: true), new("secrets", "recover", Confirm: true), new("secrets", "restore", Confirm: true),
        new("secrets", "reencrypt", Confirm: true, Host: true), new("secrets", "encrypt-string", Host: true)
    ];

    internal static async Task<IResult> ExecuteAsync(HttpContext http, IntegrationRoute route)
    {
        var ct = http.RequestAborted;
        var form = await http.Request.ReadFormAsync(ct);
        if (route.Action == "encrypt-string")
        {
            if (form["plaintext"].Count != 1 || form["purpose"].Count != 1 || form.Files.Count != 0)
            {
                return Results.BadRequest();
            }

            var encryption = http.RequestServices.GetRequiredService<ISecretEncryptionService>();
            var result = await encryption.EncryptAsync(form["plaintext"][0], form["purpose"][0], ct);
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return result.IsSuccess ? Results.Text(result.Value, "text/plain") : Outcome(result);
        }

        var name = form["name"].ToString();
        var version = form["version"].FirstOrDefault();
        var revision = form["revision"].FirstOrDefault();
        if (!route.Host && !SecretNames.IsValid(name))
        {
            return Results.BadRequest();
        }

        var service = http.RequestServices.GetRequiredService<ISecretService>();
        switch (route.Action)
        {
            case "refresh": return Outcome(await service.RefreshAsync(name, ct));
            case "invalidate": return Outcome(await service.InvalidateAsync(name, ct));
            case "invalidate-all": return Outcome(await service.InvalidateAllAsync(ct));
            case "display":
                if (string.IsNullOrEmpty(version))
                {
                    return Results.BadRequest();
                }

                var metadata = await service.GetInfoAsync(name, ct);
                if (metadata.IsFailure || metadata.Value is not { IsSecret: false, IsBinary: false, IsCurrent: true, Enabled: true, DeletedAt: null }
                    || !string.Equals(metadata.Value.Name, name, StringComparison.OrdinalIgnoreCase)
                    || metadata.Value.ExpiresAt <= (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow()
                    || metadata.Value.Version != version)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                // Re-read and verify classification and version together. No cached row authorizes disclosure.
                var display = await http.RequestServices.GetRequiredService<ISecretProvider>().GetDisplayValueAsync(name, version, ct);
                http.Response.Headers.XContentTypeOptions = "nosniff";
                return display.IsSuccess ? Results.Text(display.Value, "text/plain") : Outcome(display);
        }

        if (!service.AllowSecretOperations)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var supported = route.Action switch
        {
            "create" => service.Capabilities.Write && service.Capabilities.ConditionalCreate,
            "reencrypt" => service.Capabilities.ReEncrypt,
            "restore" => service.Capabilities.Versions && service.Capabilities.Write,
            "recover" => service.Capabilities.Recovery && service.Capabilities.Write,
            _ => service.Capabilities.Write
        };
        if (!supported)
        {
            return Results.Text("Operation unsupported.", statusCode: 409);
        }

        if (route.Action == "reencrypt")
        {
            var encryption = await service.GetEncryptionSummaryAsync(ct);
            if (encryption.IsFailure || !encryption.Value.Enabled)
            {
                return Results.Text("Encrypted writes unavailable.", statusCode: 409);
            }

            var migration = await service.ReEncryptAllAsync(ct);
            if (migration.IsFailure)
            {
                return Outcome(migration);
            }

            var report = migration.Value;
            return Results.Text($"Migrated {report.Migrated} · Skipped {report.Skipped} · Failed {report.Failed}",
                statusCode: report.Failed > 0 ? 409 : 200);
        }

        if (route.Action != "create" && string.IsNullOrWhiteSpace(revision))
        {
            return Results.BadRequest();
        }

        return route.Action switch
        {
            "create" or "replace" => await WriteAsync(service, name, route.Action == "create" ? "" : revision, form, ct),
            "enable" => Outcome(await service.EnableAsync(name, revision, ct)),
            "disable" => Outcome(await service.DisableAsync(name, revision, ct)),
            "delete" => Outcome(await service.DeleteAsync(name, revision, ct)),
            "recover" => Outcome(await service.RecoverAsync(name, revision, ct)),
            "restore" when !string.IsNullOrEmpty(version) => Outcome(await service.RestoreVersionAsync(name, version, revision, ct)),
            _ => Results.BadRequest()
        };
    }

    private static async Task<IResult> WriteAsync(ISecretService service, string name, string revision, IFormCollection form, CancellationToken ct)
    {
        var isSecret = form["publicText"] != "true";
        var type = form["contentType"].FirstOrDefault();
        var expires = DashboardDateTime.ParseUtc(form["expires"]);
        if (expires is null && !string.IsNullOrEmpty(form["expires"]))
        {
            return Results.BadRequest();
        }

        if (form.Files.GetFile("file") is { } file)
        {
            if (file.Length is <= 0 or > 16 * 1024 * 1024 || !isSecret || !string.IsNullOrEmpty(form["value"]))
            {
                return Results.BadRequest();
            }

            var bytes = new byte[file.Length];
            try
            {
                await using var stream = file.OpenReadStream();
                await stream.ReadExactlyAsync(bytes, ct);
                return Outcome(await service.SetAsync(name, bytes, string.IsNullOrWhiteSpace(type) ? "application/octet-stream" : type,
                    expiresAt: expires, expectedRevision: revision, cancellationToken: ct));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        if (form["value"].Count != 1 || string.IsNullOrEmpty(form["value"]) && form["empty"] != "true")
        {
            return Results.Text("Supply a new value or explicitly choose empty text.", statusCode: 400);
        }

        return Outcome(await service.SetAsync(name, form["value"].ToString(), isSecret, type, expiresAt: expires,
            expectedRevision: revision, cancellationToken: ct));
    }

    private static IResult Outcome(Common.IResult result)
    {
        if (result.IsSuccess)
        {
            return Results.Text("Completed.");
        }

        var code = SecretFailure.Code(result);
        return Results.Text(code, statusCode: code switch
        {
            "SecretInvalidValue" => 400,
            "SecretDenied" => 403,
            "SecretMissing" => 404,
            "SecretConflict" or "SecretUnsupported" or "SecretRecoveryExpired" or "SecretEncryptionDisabled" => 409,
            "SecretTooLarge" => 413,
            _ => 503
        });
    }
}
