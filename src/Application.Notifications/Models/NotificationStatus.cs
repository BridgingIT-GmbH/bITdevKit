namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Describes a persisted delivery without exposing its contents.</summary>
/// <example><code>var state = status.State;</code></example>
/// <param name="MessageId">The notification ID.</param>
/// <param name="TypeKey">The registered transport key.</param>
/// <param name="State">The current delivery state.</param>
/// <param name="QueuedAtUtc">The durable admission time.</param>
/// <param name="AttemptCount">The lifetime number of started attempts.</param>
/// <param name="NextAttemptAtUtc">The next eligible attempt for pending work.</param>
/// <param name="CompletedAtUtc">The final or resolved time, if available.</param>
/// <param name="ArchivedAtUtc">The archive timestamp, if archived.</param>
/// <param name="LeaseExpiresAtUtc">The expiration of the current claim.</param>
/// <param name="FailureCategory">A safe classification, when available.</param>
/// <param name="AcceptedRecipients">Confirmed accepted recipient count.</param>
/// <param name="RejectedRecipients">Confirmed rejected recipient count.</param>
public sealed record NotificationStatus(
    Guid MessageId, string TypeKey, NotificationDeliveryState State, DateTimeOffset QueuedAtUtc,
    int AttemptCount, DateTimeOffset? NextAttemptAtUtc, DateTimeOffset? CompletedAtUtc,
    DateTimeOffset? ArchivedAtUtc, DateTimeOffset? LeaseExpiresAtUtc, string FailureCategory,
    int? AcceptedRecipients, int? RejectedRecipients);

/// <summary>Tracks the lifecycle of a persisted notification.</summary>
/// <example><code>var pending = NotificationDeliveryState.Pending;</code></example>
public enum NotificationDeliveryState
{
    /// <summary>Waiting for a first or subsequent attempt.</summary>
    Pending,
    /// <summary>Claimed by a worker.</summary>
    Leased,
    /// <summary>Accepted by the transport provider.</summary>
    Accepted,
    /// <summary>Accepted for some recipients.</summary>
    PartiallyAccepted,
    /// <summary>Failed and held for review.</summary>
    Failed,
    /// <summary>Held because provider acceptance is uncertain.</summary>
    Unknown,
    /// <summary>Canceled by a caller.</summary>
    Canceled,
    /// <summary>Reached its delivery deadline.</summary>
    Expired,
    /// <summary>Closed by an operator.</summary>
    Resolved
}
