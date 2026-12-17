// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;

using BridgingIT.DevKit.Common;

/// <summary>Exposes the authenticated user's current weather API entitlements.</summary>
/// <example><code>var result = await subscriptions.GetCurrentAsync(token);</code></example>
public interface ISubscriptionContract : IModuleContract
{
    /// <summary>Returns the active plan's limits, or the provider's failure for an inactive plan.</summary>
    /// <example><code>var result = await subscriptions.GetCurrentAsync(token);</code></example>
    Task<Result<SubscriptionInfo>> GetCurrentAsync(CancellationToken cancellationToken = default);
}
