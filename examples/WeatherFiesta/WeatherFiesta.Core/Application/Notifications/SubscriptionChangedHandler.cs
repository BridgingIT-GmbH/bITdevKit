// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;
using Microsoft.Extensions.Logging;

/// <summary>Reports over-limit city lists after a plan change without deleting saved cities.</summary>
/// <example><code>await notifier.PublishAsync(new SubscriptionChangedNotification(userId, true, 3));</code></example>
public sealed class SubscriptionChangedHandler(ILogger<SubscriptionChangedHandler> logger)
    : NotificationHandlerBase<SubscriptionChangedNotification>
{
    /// <inheritdoc/>
    protected override async Task<Result> HandleAsync(
        SubscriptionChangedNotification notification, PublishOptions options, CancellationToken cancellationToken)
    {
        if (!notification.IsActive || notification.MaxCities < 0)
        {
            return Result.Success();
        }

        var count = await UserCity.CountAsync(new UserCitiesByUserSpecification(notification.UserId), null, cancellationToken);
        if (count.IsFailure)
        {
            return Result.Failure(count.Messages, count.Errors);
        }

        if (count.Value > notification.MaxCities)
        {
            logger.LogWarning("[{LogKey}] saved cities exceed new subscription limit (count={CityCount}, limit={MaxCities})",
                "CORE", count.Value, notification.MaxCities);
        }

        return Result.Success();
    }
}
