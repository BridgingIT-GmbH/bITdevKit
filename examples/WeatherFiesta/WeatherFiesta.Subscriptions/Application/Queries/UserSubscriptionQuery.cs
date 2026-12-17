// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;

/// <summary>
/// Query to retrieve the current user's subscription, auto-creating a Free plan on first access.
/// </summary>
/// <example><code>var result = await requester.SendAsync(new UserSubscriptionQuery());</code></example>
[Query]
[HandlerTimeout(5000)]
public partial class UserSubscriptionQuery
{
    [Handle]
    private async Task<Result<UserSubscriptionModel>> HandleAsync(
        IMapper mapper,
        ICurrentUserAccessor currentUserAccessor,
        UserSubscriptionService subscriptionService,
        CancellationToken cancellationToken)
    {
        var userId = currentUserAccessor.UserId;

        var subscriptionResult = await subscriptionService.GetOrCreateActiveAsync(userId, cancellationToken);
        if (subscriptionResult.IsFailure)
        {
            return subscriptionResult.Wrap<UserSubscriptionModel>();
        }

        var subscription = subscriptionResult.Value;
        var model = mapper.Map<UserSubscription, UserSubscriptionModel>(subscription);
        return Result<UserSubscriptionModel>.Success(model);
    }
}
