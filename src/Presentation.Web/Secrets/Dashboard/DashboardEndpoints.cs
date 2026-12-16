// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Secrets.Dashboard;

using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HttpResult = Microsoft.AspNetCore.Http.IResult;
using Microsoft.AspNetCore.Routing;

/// <summary>Maps authenticated secret operations separately from passive metadata reads.</summary>
/// <example><code>app.MapEndpoints();</code></example>
public sealed class DashboardEndpoints(DashboardEndpointsOptions options, IEnumerable<IntegrationDashboardRegistration> registrations) : EndpointsBase, IDashboardEndpoints
{
    /// <summary>Uses the configured dashboard group for both current and deleted views.</summary>
    /// <example><code>endpoints.Map(app);</code></example>
    public override void Map(IEndpointRouteBuilder app)
    {
        if (!IntegrationDashboardRegistration.Enabled(registrations, options, "secrets"))
        {
            return;
        }

        var group = this.MapGroup(app, options).MapGroup("/secrets").AddEndpointFilter<IntegrationOperationFilter>();
        foreach (var path in new[] { "", "/deleted" })
        {
            group.MapGet(path, (Func<HttpContext, Task<HttpResult>>)(async http =>
                Results.RazorSlice<Pages.Index, SecretsView>(await SecretsView.CreateAsync(http, path.Length > 0))))
                .WithMetadata(new IntegrationRoute("secrets"));
            group.MapGet(path + "/content", (Func<HttpContext, Task<HttpResult>>)(async http =>
                Results.RazorSlice<Pages.Content, SecretsView>(await SecretsView.CreateAsync(http, path.Length > 0))))
                .WithMetadata(new IntegrationRoute("secrets"));
        }

        foreach (var action in SecretActions.Routes)
        {
            group.MapPost("/" + action.Action, (Func<HttpContext, Task<HttpResult>>)(http => SecretActions.ExecuteAsync(http, action))).WithMetadata(action);
        }
    }
}
