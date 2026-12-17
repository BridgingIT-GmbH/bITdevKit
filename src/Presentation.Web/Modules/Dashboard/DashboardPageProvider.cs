// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Modules.Dashboard;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Shows the Modules navigation entry and overview card in hosts with a module registry.</summary>
/// <example><code>var pages = new DashboardPageProvider(options).GetPages(http);</code></example>
public sealed class DashboardPageProvider(DashboardEndpointsOptions options) : IDashboardPageProvider
{
    /// <inheritdoc/>
    public IEnumerable<DashboardPage> GetPages(HttpContext context)
    {
        if (options.DisabledPageKeys?.Contains("modules") == true ||
            context.RequestServices.GetService<IModuleRegistry>() is not { } registry)
        {
            yield break;
        }

        var path = DashboardPath.Combine(options.GroupPath, "modules");
        yield return new DashboardPage("modules", "Modules", "boxes", path)
        {
            Group = "bdk",
            GroupOrder = 0,
            Order = 11,
            Description = "Inspect modules, public contracts and registered consumers.",
            RememberedViews = new Dictionary<string, string> { ["overview"] = path, ["contracts"] = path + "/contracts" },
            Card = _ =>
            {
                var total = registry.Modules.Count;
                var enabled = registry.Modules.Count(module => module.Enabled);
                return ValueTask.FromResult(new DashboardPageCard("Modules", "modules", total.ToString())
                {
                    Detail = $"{enabled} enabled · {total - enabled} disabled",
                    Icon = "boxes",
                    Url = path,
                    Group = "bdk",
                    GroupOrder = 0,
                    Order = 11,
                    FeatureKey = "modules"
                });
            }
        };
    }
}
