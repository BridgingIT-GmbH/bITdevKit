// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Core;

using BridgingIT.DevKit.Common;

/// <summary>Reports a completed administrative deletion of a user account.</summary>
/// <example><code>var change = new UserDeletedNotification(userId);</code></example>
public sealed class UserDeletedNotification(string userId) : NotificationBase
{
    /// <summary>Gets the identifier of the deleted user.</summary>
    /// <example><code>var id = change.UserId;</code></example>
    public string UserId { get; } = userId;
}
