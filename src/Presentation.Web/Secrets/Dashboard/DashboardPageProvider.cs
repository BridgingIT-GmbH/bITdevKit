// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Secrets.Dashboard;

using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;

/// <summary>Provides independent navigation to secret metadata and deleted names.</summary>
/// <example><code>var pages = provider.GetPages(http);</code></example>
public sealed class DashboardPageProvider(DashboardEndpointsOptions options, IEnumerable<IntegrationDashboardRegistration> registrations) : IDashboardPageProvider
{
    /// <summary>Contributes only the explicitly enabled Secrets page.</summary>
    /// <example><code>var page = provider.GetPages(http).Single();</code></example>
    public IEnumerable<DashboardPage> GetPages(HttpContext context)
    {
        if (!IntegrationDashboardRegistration.Enabled(registrations, options, "secrets"))
        {
            yield break;
        }

        var root = DashboardPath.Combine(context.Request.PathBase, options.GroupPath, "secrets");
        yield return new("secrets", "Secrets", "key", root)
        {
            Group = "bdk", GroupOrder = 0, Order = 33, ShowOnIndex = false,
            RememberedViews = new Dictionary<string, string> { ["current"] = root, ["deleted"] = root + "/deleted" }
        };
    }
}
