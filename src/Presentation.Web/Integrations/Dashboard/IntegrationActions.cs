// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Integrations.Dashboard;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using IResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Shares eligibility rules between the integration forms and the protected POST handlers.</summary>
/// <example><code>certificates.WithDashboard(d => d.AllowOperations().WithOperationsPolicy("Manage"));</code></example>
public static class IntegrationActions
{
    internal static readonly IntegrationRoute[] Routes =
    [
        new("certificates", "validate"), new("certificates", "load"), new("certificates", "reload"),
        new("certificates", "retry"), new("certificates", "reload-all", Confirm: true, Host: true),
        new("access-tokens", "acquire"), new("access-tokens", "renew"), new("access-tokens", "invalidate"),
        new("access-tokens", "retry"), new("http-clients", "test")
    ];

    internal static bool Eligible(CertificateStatus status, string action) => action switch
    {
        "load" => status is { LoadingMode: CertificateLoadingMode.OnDemand, LoadState: CertificateLoadState.NotLoaded },
        "validate" => status.Details is not null,
        "reload" => status.Source != "Memory" && status.LoadState != CertificateLoadState.NotLoaded,
        "retry" => status.Source != "Memory" && status.ErrorCode is not null,
        _ => false
    };

    internal static bool Eligible(AccessTokenStatus status, string action) =>
        status.Enabled && status.State is not ("Disabled" or "Configuration error" or "InvalidConfiguration") && action switch
        {
            "acquire" => status.State is "Unused" or "Expired" or "Invalidated",
            "renew" => status.IsUsable && status.State != "Renewing",
            "invalidate" => status.IsUsable || status.State is "Renewing" or "Acquiring",
            "retry" => status.State == "Failed" || status.LastFailure is not null,
            _ => false
        };

    internal static bool Eligible(ExternalApiStatus check) =>
        check is { Enabled: true, State: "Not tested" or "Healthy" or "Degraded" or "Unhealthy" };

    internal static async Task<IResult> ExecuteAsync(HttpContext http, IntegrationRoute route)
    {
        var services = http.RequestServices;
        var ct = http.RequestAborted;
        var name = (await http.Request.ReadFormAsync(ct))["name"].ToString();
        if (route.Feature == "certificates")
        {
            var provider = services.GetRequiredService<ICertificateStatusProvider>();
            if (route.Action == "reload-all")
            {
                var all = provider.GetAll();
                if (all.IsFailure || !all.Value.Any(c => Eligible(c, "reload")))
                {
                    return Ineligible();
                }

                var batch = await services.GetRequiredService<ICertificateOperations>().ReloadAllAsync(ct);
                if (batch.IsFailure)
                {
                    return ResultText(false);
                }

                var results = batch.Value.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
                var outcomes = all.Value.Select(c =>
                {
                    if (!Eligible(c, "reload"))
                    {
                        return (c.Name, Outcome: "Skipped", Failed: false);
                    }

                    var updated = results.GetValueOrDefault(c.Name);
                    var failed = updated == null || updated.ErrorCode != null || updated.LastOutcome is "Failed" or "Missing";
                    return (c.Name, Outcome: updated?.LastOutcome ?? "Failed", Failed: failed);
                }).ToArray();
                return Results.Text(string.Join("\n", outcomes.Select(c => $"{c.Name} · {c.Outcome}")),
                    statusCode: outcomes.Any(c => c.Failed) ? 409 : 200);
            }

            var status = provider.GetStatus(name);
            if (status.IsFailure || !Eligible(status.Value, route.Action))
            {
                return Ineligible();
            }

            var operations = services.GetRequiredService<ICertificateOperations>();
            var result = route.Action switch
            {
                "load" => await operations.LoadAsync(name, ct),
                "reload" => await operations.ReloadAsync(name, ct),
                "validate" => await operations.ValidateAsync(name, ct),
                "retry" => await operations.RetryAsync(name, ct),
                _ => Result<CertificateStatus>.Failure()
            };
            return ResultText(result.IsSuccess);
        }

        if (route.Feature == "access-tokens")
        {
            var status = services.GetRequiredService<IAccessTokenStatusProvider>().GetStatus(name);
            if (status.IsFailure || !Eligible(status.Value, route.Action))
            {
                return Ineligible();
            }

            var tokens = services.GetRequiredService<IAccessTokenProvider>();
            return ResultText(route.Action switch
            {
                "acquire" => (await tokens.GetAsync(name, ct)).IsSuccess,
                "renew" or "retry" => (await tokens.RenewAsync(name, ct)).IsSuccess,
                "invalidate" => (await tokens.InvalidateAsync(name, ct)).IsSuccess,
                _ => false
            });
        }

        var client = services.GetRequiredService<IHttpClientStatusProvider>().GetStatus(name);
        if (client.IsFailure || client.Value.ConfigurationError)
        {
            return Ineligible();
        }

        var checks = services.GetRequiredService<IExternalApiCheck>();
        var check = checks.GetStatus(name);
        if (check.IsFailure || !Eligible(check.Value))
        {
            return Ineligible();
        }

        var test = await checks.TestAsync(name, ct);
        return ResultText(test.IsSuccess && test.Value.State is "Healthy" or "Degraded" && test.Value.BlockedReason is null);
    }

    private static IResult Ineligible() => Results.Text("Action unavailable for this registration.", statusCode: 409);

    private static IResult ResultText(bool success) => success ? Results.Text("Completed.") : Results.Text("Operation failed.", statusCode: 502);
}
