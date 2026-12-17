// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Modules.Dashboard;

using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>Maps read-only module pages and fragments under the authorized dashboard group.</summary>
/// <example><code>new DashboardEndpoints(options).Map(app);</code></example>
public sealed class DashboardEndpoints(DashboardEndpointsOptions options = null) : EndpointsBase, IDashboardEndpoints
{
    /// <inheritdoc/>
    public override void Map(IEndpointRouteBuilder app)
    {
        if (options is not { Enabled: true } || options.DisabledPageKeys?.Contains("modules") == true)
        {
            return;
        }

        var path = DashboardPath.Combine(options.GroupPath, "modules");
        var group = this.MapGroup(app, options).MapGroup("/modules").WithTags("_bdk.Dashboard");
        foreach (var contracts in new[] { false, true })
        {
            var route = contracts ? "/contracts" : string.Empty;
            group.MapGet(route, (HttpContext http) => ModulesDashboardHandlers.Render(http, path, contracts, false));
            group.MapGet(route + "/content", (HttpContext http) => ModulesDashboardHandlers.Render(http, path, contracts, true));
        }
    }
}
