// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;

using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;

/// <summary>Delegates current access checks to the Subscriptions application pipeline.</summary>
/// <example><code>var plan = await contract.GetCurrentAsync(token);</code></example>
public sealed class SubscriptionContract(IRequester requester) : ISubscriptionContract
{
    /// <inheritdoc/>
    public Task<Result<SubscriptionInfo>> GetCurrentAsync(CancellationToken cancellationToken = default)
        => requester.SendAsync(new SubscriptionInfoQuery(), cancellationToken: cancellationToken);
}
