// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;

using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Core;

/// <summary>Removes the subscription for an administratively deleted account. Repeated notifications are harmless.</summary>
/// <example><code>await notifier.PublishAsync(new UserDeletedNotification(id));</code></example>
public sealed class UserDeletedHandler : NotificationHandlerBase<UserDeletedNotification>
{
    /// <inheritdoc/>
    protected override async Task<Result> HandleAsync(UserDeletedNotification notification, PublishOptions options, CancellationToken cancellationToken)
    {
        var current = await UserSubscription.FindAllAsync(new SubscriptionByUserSpecification(notification.UserId), null, cancellationToken);
        if (current.IsFailure)
        {
            return Result.Failure(current.Messages, current.Errors);
        }

        foreach (var subscription in current.Value)
        {
            var deleted = await subscription.DeleteAsync(cancellationToken);
            if (deleted.IsFailure)
            {
                return Result.Failure(deleted.Messages, deleted.Errors);
            }
        }

        return Result.Success();
    }
}
