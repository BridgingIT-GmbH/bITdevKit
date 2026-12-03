namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Stores delivery metadata independently of the notification payload.</summary>
/// <example><code>var row = new NotificationOutboxRecord { Id = id, TypeKey = "email" };</code></example>
public class NotificationOutboxRecord
{
    private bool replay;
    private string admissionRejectionReason;

    /// <summary>The unique notification ID.</summary>
    /// <example><code>var id = row.Id;</code></example>
    public Guid Id { get; set; }

    /// <summary>The application correlation ID captured when the notification was queued.</summary>
    /// <example><code>row.CorrelationId = "reservation-123";</code></example>
    public string CorrelationId { get; set; }

    /// <summary>The stable transport registration key.</summary>
    /// <example><code>row.TypeKey = "email";</code></example>
    public string TypeKey { get; set; }

    /// <summary>The indexed transport key and payload version.</summary>
    /// <example><code>row.DeliveryKey = "email:1";</code></example>
    public string DeliveryKey { get; set; }

    /// <summary>The version of the serialized message.</summary>
    /// <example><code>row.PayloadVersion = 1;</code></example>
    public int PayloadVersion { get; set; }

    /// <summary>The stable content fingerprint for duplicate admission.</summary>
    /// <example><code>row.Fingerprint = fingerprint;</code></example>
    public string Fingerprint { get; set; }

    /// <summary>The provider-neutral optimistic concurrency token.</summary>
    /// <example><code>row.Revision = Guid.NewGuid();</code></example>
    public Guid Revision { get; set; }

    /// <summary>The current delivery state.</summary>
    /// <example><code>row.State = NotificationDeliveryState.Pending;</code></example>
    public NotificationDeliveryState State { get; set; }

    /// <summary>The admission timestamp in UTC.</summary>
    /// <example><code>var timestamp = row.QueuedAt;</code></example>
    public DateTimeOffset QueuedAt { get; set; }

    /// <summary>The next eligible attempt in UTC.</summary>
    /// <example><code>var due = row.NextAttemptAt;</code></example>
    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>The delivery deadline in UTC, if supplied.</summary>
    /// <example><code>var deadline = row.ExpiresAt;</code></example>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>The original token of the active claim.</summary>
    /// <example><code>var token = row.LeaseToken;</code></example>
    public Guid? LeaseToken { get; set; }

    /// <summary>The claim deadline in UTC.</summary>
    /// <example><code>var deadline = row.LeaseExpiresAt;</code></example>
    public DateTimeOffset? LeaseExpiresAt { get; set; }

    /// <summary>The active claim's attempt start timestamp.</summary>
    /// <example><code>var started = row.AttemptStartedAt;</code></example>
    public DateTimeOffset? AttemptStartedAt { get; set; }

    /// <summary>The number of started attempts over the lifetime of the notification.</summary>
    /// <example><code>var attempts = row.AttemptCount;</code></example>
    public int AttemptCount { get; set; }

    /// <summary>The number of attempts since admission or the most recent explicit retry.</summary>
    /// <example><code>var attempts = row.AttemptsInCycle;</code></example>
    public int AttemptsInCycle { get; set; }

    /// <summary>The terminal or resolved timestamp.</summary>
    /// <example><code>var completed = row.CompletedAt;</code></example>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>The archived timestamp.</summary>
    /// <example><code>var archived = row.ArchivedAt;</code></example>
    public DateTimeOffset? ArchivedAt { get; set; }

    /// <summary>The protected audit handoff bound to this notification ID.</summary>
    /// <example><code>var handoff = row.AuditHandoff;</code></example>
    public string AuditHandoff { get; set; }

    /// <summary>The hashed provider scope recorded when the transport attempt begins.</summary>
    /// <example><code>var scope = row.AttemptScope;</code></example>
    public string AttemptScope { get; set; }

    /// <summary>The provider scope that must still match before retrying an unknown outcome.</summary>
    /// <example><code>var scope = row.RequiredRetryScope;</code></example>
    public string RequiredRetryScope { get; set; }

    /// <summary>The timestamp of confirmed provider acceptance, including partial handoff.</summary>
    /// <example><code>var acceptedAt = row.AcceptedAt;</code></example>
    public DateTimeOffset? AcceptedAt { get; set; }

    /// <summary>The original disposition of the most recent transport attempt.</summary>
    /// <example><code>var disposition = row.LastDisposition;</code></example>
    public NotificationTransportDisposition? LastDisposition { get; set; }

    /// <summary>The safe diagnostic category.</summary>
    /// <example><code>row.FailureCategory = "timeout";</code></example>
    public string FailureCategory { get; set; }

    /// <summary>The stable Internet Message-ID for email.</summary>
    /// <example><code>var internetId = row.InternetMessageId;</code></example>
    public string InternetMessageId { get; set; }

    /// <summary>The safe count of accepted recipients.</summary>
    /// <example><code>var count = row.AcceptedRecipients;</code></example>
    public int? AcceptedRecipients { get; set; }

    /// <summary>The safe count of rejected recipients.</summary>
    /// <example><code>var count = row.RejectedRecipients;</code></example>
    public int? RejectedRecipients { get; set; }

    /// <summary>The explicit operator disposition for a held outcome.</summary>
    /// <example><code>var resolution = row.Resolution;</code></example>
    public NotificationResolution? Resolution { get; set; }

    /// <summary>The delivery state before operator resolution.</summary>
    /// <example><code>var original = row.ResolvedState;</code></example>
    public NotificationDeliveryState? ResolvedState { get; set; }

    /// <summary>The optional safe summary supplied by the registered type.</summary>
    /// <example><code>row.Summary = "Reservation confirmation";</code></example>
    public string Summary { get; set; }

    /// <summary>Projects delivery state without reading message content.</summary>
    /// <example><code>var status = row.ToStatus();</code></example>
    public NotificationStatus ToStatus() => new(
        this.Id, this.TypeKey, this.State, this.QueuedAt,
        this.AttemptCount, this.State == NotificationDeliveryState.Pending ? this.NextAttemptAt : null,
        this.CompletedAt, this.ArchivedAt, this.LeaseExpiresAt,
        this.FailureCategory, this.AcceptedRecipients, this.RejectedRecipients);

    internal NotificationOutboxRecord Copy() => (NotificationOutboxRecord)this.MemberwiseClone();

    internal bool IsReplay() => this.replay;

    internal void MarkReplay() => this.replay = true;

    internal void ClearAdmissionRejectionReason() => this.admissionRejectionReason = null;

    internal string GetAdmissionRejectionReason() => this.admissionRejectionReason;

    internal void MarkInvalidAdmission() => this.admissionRejectionReason = "validation-failed";

    internal void MarkConflictingAdmission() => this.admissionRejectionReason = "id-conflict";
}

/// <summary>Records how an operator closed an unresolved notification.</summary>
/// <example><code>var decision = NotificationResolution.ClosedWithoutResend;</code></example>
public enum NotificationResolution
{
    /// <summary>An operator confirmed provider acceptance.</summary>
    ConfirmedAccepted,
    /// <summary>An operator closed the item without resending it.</summary>
    ClosedWithoutResend
}
