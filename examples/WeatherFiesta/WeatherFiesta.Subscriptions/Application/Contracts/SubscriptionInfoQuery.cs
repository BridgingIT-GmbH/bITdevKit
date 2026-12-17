// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;

using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;

/// <summary>Resolves the authenticated user inside the provider so callers cannot request someone else's plan.</summary>
/// <example><code>var result = await requester.SendAsync(new SubscriptionInfoQuery());</code></example>
[Query]
public partial class SubscriptionInfoQuery
{
    [Handle]
    private async Task<Result<SubscriptionInfo>> HandleAsync(
        ICurrentUserAccessor user, UserSubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var current = await subscriptions.GetOrCreateActiveAsync(user.UserId, cancellationToken);
        if (current.IsFailure)
        {
            return current.Wrap<SubscriptionInfo>();
        }

        var plan = current.Value.Plan;
        var limits = plan.Details;
        return current.Wrap(new SubscriptionInfo(plan.Value, limits.MaxCities, limits.MaxForecastDays,
            limits.AllowsComparison, limits.AllowsExport));
    }
}
