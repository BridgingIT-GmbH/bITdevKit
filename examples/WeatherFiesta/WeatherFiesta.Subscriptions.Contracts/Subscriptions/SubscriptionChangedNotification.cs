// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;

using BridgingIT.DevKit.Common;

/// <summary>Reports a committed change to the user's plan or access status.</summary>
/// <example><code>var change = new SubscriptionChangedNotification(id, true, 3);</code></example>
public sealed class SubscriptionChangedNotification(string userId, bool isActive, int maxCities) : NotificationBase
{
    /// <summary>Gets the affected account.</summary>
    /// <example><code>var user = change.UserId;</code></example>
    public string UserId { get; } = userId;

    /// <summary>Indicates whether the plan was active when updated.</summary>
    /// <example><code>var active = change.IsActive;</code></example>
    public bool IsActive { get; } = isActive;

    /// <summary>Gets the new city limit, negative for unlimited plans.</summary>
    /// <example><code>var maximum = change.MaxCities;</code></example>
    public int MaxCities { get; } = maxCities;
}
