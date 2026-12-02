namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Sets the delivery window for a durable notification.</summary>
/// <example><code>var options = new NotificationQueueOptions(DateTimeOffset.UtcNow.AddHours(1));</code></example>
/// <param name="NotBeforeUtc">The first eligible delivery time.</param>
/// <param name="ExpiresAtUtc">The deadline for starting another attempt.</param>
public sealed record NotificationQueueOptions(DateTimeOffset? NotBeforeUtc = null, DateTimeOffset? ExpiresAtUtc = null);
