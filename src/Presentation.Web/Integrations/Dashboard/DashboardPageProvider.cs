// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Integrations.Dashboard;

using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Contributes the shared integration catalog and one passive readiness card.</summary>
/// <example><code>var pages = provider.GetPages(context);</code></example>
public sealed class DashboardPageProvider(DashboardEndpointsOptions options, IEnumerable<IntegrationDashboardRegistration> registrations) : IDashboardPageProvider
{
    /// <summary>Lists all five views when any integration enables the dashboard.</summary>
    /// <example><code>var page = provider.GetPages(http).Single();</code></example>
    public IEnumerable<DashboardPage> GetPages(HttpContext context)
    {
        if (!IntegrationDashboardRegistration.Enabled(registrations, options, "integrations"))
        {
            yield break;
        }

        var root = DashboardPath.Combine(context.Request.PathBase, options.GroupPath, "integrations");
        yield return new("integrations", "Integrations", "diagram-3", root)
        {
            Group = "bdk", GroupOrder = 0, Order = 32,
            Description = "Certificates, access tokens and outbound HTTP",
            RememberedViews = IntegrationView.Tabs.Keys.ToDictionary(key => key, key => IntegrationView.Path(root, key)),
            Card = http =>
            {
                var snapshot = IntegrationSnapshot.Read(http);
                var checks = snapshot.Health().ToArray();
                var measured = checks.Where(c => c.Health.HasValue).ToArray();
                var value = measured.Length == 0 ? "Not checked" : measured.Min(c => c.Health).ToString();
                if (snapshot.Unavailable)
                {
                    value = "Unavailable";
                }

                return ValueTask.FromResult(new DashboardPageCard("Integrations", "Readiness", value)
                {
                    Group = "bdk", GroupOrder = 0, Order = 32, Icon = "diagram-3", FeatureKey = "integrations", Url = root,
                    Detail = $"{checks.Length} registered, {measured.Count(c => c.Health != HealthStatus.Healthy)} affected, {checks.Length - measured.Length} neutral"
                });
            }
        };
    }
}
