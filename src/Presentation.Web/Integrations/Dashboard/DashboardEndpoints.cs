// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Integrations.Dashboard;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HttpResult = Microsoft.AspNetCore.Http.IResult;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Maps the integration views, refresh fragments and fixed management routes below the dashboard group.</summary>
/// <example><code>app.MapEndpoints();</code></example>
public sealed class DashboardEndpoints(DashboardEndpointsOptions options, IEnumerable<IntegrationDashboardRegistration> registrations) : EndpointsBase, IDashboardEndpoints
{
    internal static readonly DashboardWorkloadChart[] Charts =
    [
        new("Certificate activity", "operations/s", [new("bdk_certificates_loads", "Loads and reloads"),
            new("bdk_certificates_rotations", "Rotations"), new("bdk_certificates_reload_recoveries", "Recoveries")]),
        new("Token activity", "operations/s", [new("bdk_access_tokens_requests", "Requests"),
            new("bdk_access_tokens_acquisitions", "Acquisitions and renewals"), new("bdk_access_tokens_retries", "Retries"),
            new("bdk_access_tokens_recoveries", "Recoveries")]),
        new("HTTP activity", "operations/s", [new("bdk_httpclients_requests", "Requests"), new("bdk_httpclients_checks", "External API tests"),
            new("bdk_httpclients_failures", "Failures"), new("bdk_httpclients_retries", "Retries"), new("bdk_httpclients_recoveries", "Recoveries")]),
        new("Mean duration", "ms", [new("bdk_certificates_load_duration", "Certificate", true),
            new("bdk_access_tokens_acquisition_duration", "Token", true), new("bdk_httpclients_request_duration", "HTTP", true)])
    ];

    /// <summary>Inherits all host access requirements before adding feature-specific checks.</summary>
    /// <example><code>endpoints.Map(app);</code></example>
    public override void Map(IEndpointRouteBuilder app)
    {
        if (!IntegrationDashboardRegistration.Enabled(registrations, options, "integrations"))
        {
            return;
        }

        var group = this.MapGroup(app, options).MapGroup("/integrations").AddEndpointFilter<IntegrationOperationFilter>();
        foreach (var tab in IntegrationView.Tabs.Keys)
        {
            var path = IntegrationView.Path("", tab);
            group.MapGet(path, (Func<HttpContext, Task<HttpResult>>)(async http =>
                Results.RazorSlice<Pages.Index, IntegrationView>(await IntegrationView.CreateAsync(http, tab))))
                .WithMetadata(new IntegrationRoute(tab));
            group.MapGet(path + "/content", (Func<HttpContext, Task<HttpResult>>)(async http =>
                Results.RazorSlice<Pages.Content, IntegrationView>(await IntegrationView.CreateAsync(http, tab))))
                .WithMetadata(new IntegrationRoute(tab));
        }

        var metrics = app.ServiceProvider.GetService<IMetricsService>() is not null;
        var history = new DashboardMetricsHistory(Charts.SelectMany(chart => chart.Series),
            app.ServiceProvider.GetService<TimeProvider>(), "integrations", app.ServiceProvider.GetService<IMetricsControl>(), metrics);
        app.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(history.Dispose);
        group.MapGet("/diagnostics/data", () => Results.Json(history.Snapshot(metrics)))
            .WithMetadata(new IntegrationRoute("diagnostics"));

        foreach (var action in IntegrationActions.Routes)
        {
            group.MapPost($"/{action.Feature}/{action.Action}", (Func<HttpContext, Task<HttpResult>>)(http => IntegrationActions.ExecuteAsync(http, action)))
                .WithMetadata(action);
        }
    }
}
