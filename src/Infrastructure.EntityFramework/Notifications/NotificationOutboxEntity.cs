namespace BridgingIT.DevKit.Infrastructure.Notifications;

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

/// <summary>Maps a notification's metadata and content to one outbox row.</summary>
/// <example><code>public DbSet&lt;NotificationOutboxEntity&gt; NotificationOutbox { get; set; }</code></example>
[Table("__Notifications_Outbox")]
[Index(nameof(ArchivedAtEpochMilliseconds), nameof(State), nameof(QueuedAtEpochMilliseconds), nameof(Id))]
[Index(nameof(ArchivedAtEpochMilliseconds), nameof(State), nameof(NextAttemptAtEpochMilliseconds))]
[Index(nameof(ArchivedAtEpochMilliseconds), nameof(State), nameof(LeaseExpiresAtEpochMilliseconds), nameof(Id))]
[Index(nameof(ArchivedAtEpochMilliseconds), nameof(QueuedAtEpochMilliseconds), nameof(Id))]
[Index(nameof(State), nameof(ExpiresAtEpochMilliseconds))]
[Index(nameof(ArchivedAtEpochMilliseconds), nameof(CompletedAtEpochMilliseconds))]
public sealed class NotificationOutboxEntity
{
    /// <summary>The unique notification ID.</summary>
    /// <example><code>var id = row.Id;</code></example>
    [Key]
    public Guid Id { get; set; }

    /// <summary>The application correlation ID captured when the notification was queued.</summary>
    /// <example><code>row.CorrelationId = "reservation-123";</code></example>
    [MaxLength(BridgingIT.DevKit.Common.CorrelationId.MaximumLength)]
    public string CorrelationId { get; set; }

    /// <summary>The stable transport registration key.</summary>
    /// <example><code>row.TypeKey = "email";</code></example>
    [Required, MaxLength(120)]
    public string TypeKey { get; set; }

    /// <summary>The indexed transport key and payload version.</summary>
    /// <example><code>row.DeliveryKey = "email:1";</code></example>
    [Required, MaxLength(131)]
    public string DeliveryKey { get; set; }

    /// <summary>The version of the serialized message.</summary>
    /// <example><code>row.PayloadVersion = 1;</code></example>
    public int PayloadVersion { get; set; }

    /// <summary>The stable content fingerprint for duplicate admission.</summary>
    /// <example><code>row.Fingerprint = fingerprint;</code></example>
    [Required, MaxLength(64)]
    public string Fingerprint { get; set; }

    /// <summary>The persisted optimistic concurrency token.</summary>
    /// <example><code>row.Revision = Guid.NewGuid();</code></example>
    [ConcurrencyCheck]
    public Guid Revision { get; set; }

    /// <summary>The current delivery state.</summary>
    /// <example><code>var state = row.State;</code></example>
    public int State { get; set; }

    /// <summary>The admission timestamp in UTC.</summary>
    /// <example><code>var timestamp = row.QueuedAt;</code></example>
    [NotMapped]
    public DateTimeOffset QueuedAt
    {
        get => DateTimeOffset.FromUnixTimeMilliseconds(this.QueuedAtEpochMilliseconds);
        set => this.QueuedAtEpochMilliseconds = value.ToUnixTimeMilliseconds();
    }

    /// <summary>The storage value for <see cref="QueuedAt"/> in UTC Unix milliseconds.</summary>
    /// <example><code>var value = row.QueuedAtEpochMilliseconds;</code></example>
    [Column(nameof(QueuedAt))]
    public long QueuedAtEpochMilliseconds { get; private set; }

    /// <summary>The next eligible attempt in UTC.</summary>
    /// <example><code>var due = row.NextAttemptAt;</code></example>
    [NotMapped]
    public DateTimeOffset NextAttemptAt
    {
        get => DateTimeOffset.FromUnixTimeMilliseconds(this.NextAttemptAtEpochMilliseconds);
        set => this.NextAttemptAtEpochMilliseconds = value.ToUnixTimeMilliseconds();
    }

    /// <summary>The storage value for <see cref="NextAttemptAt"/> in UTC Unix milliseconds.</summary>
    /// <example><code>var value = row.NextAttemptAtEpochMilliseconds;</code></example>
    [Column(nameof(NextAttemptAt))]
    public long NextAttemptAtEpochMilliseconds { get; private set; }

    /// <summary>The delivery deadline in UTC, if supplied.</summary>
    /// <example><code>var deadline = row.ExpiresAt;</code></example>
    [NotMapped]
    public DateTimeOffset? ExpiresAt
    {
        get => this.ExpiresAtEpochMilliseconds is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
        set => this.ExpiresAtEpochMilliseconds = value?.ToUnixTimeMilliseconds();
    }

    /// <summary>The storage value for <see cref="ExpiresAt"/> in UTC Unix milliseconds.</summary>
    /// <example><code>var value = row.ExpiresAtEpochMilliseconds;</code></example>
    [Column(nameof(ExpiresAt))]
    public long? ExpiresAtEpochMilliseconds { get; private set; }

    /// <summary>The original token of the active claim.</summary>
    /// <example><code>var token = row.LeaseToken;</code></example>
    public Guid? LeaseToken { get; set; }

    /// <summary>The claim deadline in UTC.</summary>
    /// <example><code>var deadline = row.LeaseExpiresAt;</code></example>
    [NotMapped]
    public DateTimeOffset? LeaseExpiresAt
    {
        get => this.LeaseExpiresAtEpochMilliseconds is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
        set => this.LeaseExpiresAtEpochMilliseconds = value?.ToUnixTimeMilliseconds();
    }

    /// <summary>The storage value for <see cref="LeaseExpiresAt"/> in UTC Unix milliseconds.</summary>
    /// <example><code>var value = row.LeaseExpiresAtEpochMilliseconds;</code></example>
    [Column(nameof(LeaseExpiresAt))]
    public long? LeaseExpiresAtEpochMilliseconds { get; private set; }

    /// <summary>The active claim's attempt start timestamp.</summary>
    /// <example><code>var started = row.AttemptStartedAt;</code></example>
    [NotMapped]
    public DateTimeOffset? AttemptStartedAt
    {
        get => this.AttemptStartedAtEpochMilliseconds is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
        set => this.AttemptStartedAtEpochMilliseconds = value?.ToUnixTimeMilliseconds();
    }

    /// <summary>The storage value for <see cref="AttemptStartedAt"/> in UTC Unix milliseconds.</summary>
    /// <example><code>var value = row.AttemptStartedAtEpochMilliseconds;</code></example>
    [Column(nameof(AttemptStartedAt))]
    public long? AttemptStartedAtEpochMilliseconds { get; private set; }

    /// <summary>The number of started attempts over the lifetime of the notification.</summary>
    /// <example><code>var attempts = row.AttemptCount;</code></example>
    public int AttemptCount { get; set; }

    /// <summary>The number of attempts since admission or the most recent explicit retry.</summary>
    /// <example><code>var attempts = row.AttemptsInCycle;</code></example>
    public int AttemptsInCycle { get; set; }

    /// <summary>The terminal or resolved timestamp.</summary>
    /// <example><code>var completed = row.CompletedAt;</code></example>
    [NotMapped]
    public DateTimeOffset? CompletedAt
    {
        get => this.CompletedAtEpochMilliseconds is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
        set => this.CompletedAtEpochMilliseconds = value?.ToUnixTimeMilliseconds();
    }

    /// <summary>The storage value for <see cref="CompletedAt"/> in UTC Unix milliseconds.</summary>
    /// <example><code>var value = row.CompletedAtEpochMilliseconds;</code></example>
    [Column(nameof(CompletedAt))]
    public long? CompletedAtEpochMilliseconds { get; private set; }

    /// <summary>The archived timestamp.</summary>
    /// <example><code>var archived = row.ArchivedAt;</code></example>
    [NotMapped]
    public DateTimeOffset? ArchivedAt
    {
        get => this.ArchivedAtEpochMilliseconds is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
        set => this.ArchivedAtEpochMilliseconds = value?.ToUnixTimeMilliseconds();
    }

    /// <summary>The storage value for <see cref="ArchivedAt"/> in UTC Unix milliseconds.</summary>
    /// <example><code>var value = row.ArchivedAtEpochMilliseconds;</code></example>
    [Column(nameof(ArchivedAt))]
    public long? ArchivedAtEpochMilliseconds { get; private set; }

    /// <summary>The protected audit handoff bound to this notification ID.</summary>
    /// <example><code>var handoff = row.AuditHandoff;</code></example>
    public string AuditHandoff { get; set; }

    /// <summary>The hashed provider scope recorded when the transport attempt begins.</summary>
    /// <example><code>var scope = row.AttemptScope;</code></example>
    [MaxLength(64)]
    public string AttemptScope { get; set; }

    /// <summary>The provider scope that must still match before retrying an unknown outcome.</summary>
    /// <example><code>var scope = row.RequiredRetryScope;</code></example>
    [MaxLength(64)]
    public string RequiredRetryScope { get; set; }

    /// <summary>The timestamp of confirmed provider acceptance, including partial handoff.</summary>
    /// <example><code>var acceptedAt = row.AcceptedAt;</code></example>
    [NotMapped]
    public DateTimeOffset? AcceptedAt
    {
        get => this.AcceptedAtEpochMilliseconds is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
        set => this.AcceptedAtEpochMilliseconds = value?.ToUnixTimeMilliseconds();
    }

    /// <summary>The storage value for <see cref="AcceptedAt"/> in UTC Unix milliseconds.</summary>
    /// <example><code>var value = row.AcceptedAtEpochMilliseconds;</code></example>
    [Column(nameof(AcceptedAt))]
    public long? AcceptedAtEpochMilliseconds { get; private set; }

    /// <summary>The original disposition of the most recent transport attempt.</summary>
    /// <example><code>var disposition = row.LastDisposition;</code></example>
    public int? LastDisposition { get; set; }

    /// <summary>The safe diagnostic category.</summary>
    /// <example><code>row.FailureCategory = "timeout";</code></example>
    [MaxLength(120)]
    public string FailureCategory { get; set; }

    /// <summary>The stable Internet Message-ID for email.</summary>
    /// <example><code>var internetId = row.InternetMessageId;</code></example>
    [MaxLength(256)]
    public string InternetMessageId { get; set; }

    /// <summary>The safe count of accepted recipients.</summary>
    /// <example><code>var count = row.AcceptedRecipients;</code></example>
    public int? AcceptedRecipients { get; set; }

    /// <summary>The safe count of rejected recipients.</summary>
    /// <example><code>var count = row.RejectedRecipients;</code></example>
    public int? RejectedRecipients { get; set; }

    /// <summary>The explicit operator disposition for a held outcome.</summary>
    /// <example><code>var resolution = row.Resolution;</code></example>
    public int? Resolution { get; set; }

    /// <summary>The delivery state before operator resolution.</summary>
    /// <example><code>var original = row.ResolvedState;</code></example>
    public int? ResolvedState { get; set; }

    /// <summary>The optional safe summary supplied by the registered type.</summary>
    /// <example><code>row.Summary = "Reservation confirmation";</code></example>
    [MaxLength(256)]
    public string Summary { get; set; }

    /// <summary>The content stored in dedicated columns on this row.</summary>
    /// <example><code>var content = row.Content;</code></example>
    [Required]
    public NotificationOutboxContent Content { get; set; }
}

/// <summary>Groups the serialized payload and binary parts on the outbox entity.</summary>
/// <example><code>var content = new NotificationOutboxContent { Payload = data, BinaryParts = [] };</code></example>
[ComplexType]
public sealed class NotificationOutboxContent
{
    /// <summary>The serialized notification payload.</summary>
    /// <example><code>var data = row.Content.Payload;</code></example>
    [Required, Column(nameof(Payload))]
    public byte[] Payload { get; set; }

    /// <summary>The ordered binary parts, each stored with a length prefix.</summary>
    /// <example><code>var bytes = row.Content.BinaryParts.Length;</code></example>
    [Required, Column(nameof(BinaryParts))]
    public byte[] BinaryParts { get; set; }
}

/// <summary>Exposes the shared notification table on a relational context.</summary>
/// <example><code>public class ReservationsContext : DbContext, INotificationOutboxContext { /* DbSet */ }</code></example>
public interface INotificationOutboxContext
{
    /// <summary>The outbox rows for every registered notification type.</summary>
    /// <example><code>var rows = context.NotificationOutbox;</code></example>
    DbSet<NotificationOutboxEntity> NotificationOutbox { get; set; }
}
