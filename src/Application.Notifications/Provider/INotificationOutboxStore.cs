namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Persists notification payloads and coordinates claims across workers.</summary>
/// <example><code>var result = await store.AdmitAsync(row, payload, cancellationToken);</code></example>
public interface INotificationOutboxStore
{
    /// <summary>Waits for the database that owns the outbox when the store uses host-managed readiness.</summary>
    /// <example><code>await store.WaitUntilReadyAsync(cancellationToken);</code></example>
    Task WaitUntilReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The maximum number of history records that one search can materialize.</summary>
    /// <example><code>var requested = Math.Min(50, store.HistoryReadLimit);</code></example>
    int HistoryReadLimit => 200;

    /// <summary>Atomically stores the notification and returns its original receipt on a matching replay.</summary>
    Task<Result<NotificationReceipt>> AdmitAsync(NotificationOutboxRecord record, NotificationPayload payload, CancellationToken cancellationToken);

    /// <summary>Reads one notification's metadata.</summary>
    Task<NotificationOutboxRecord> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads only the separately stored transport payload.</summary>
    Task<NotificationPayload> LoadPayloadAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads bounded eligible notifications in FIFO order.</summary>
    Task<IReadOnlyList<NotificationOutboxRecord>> SelectDueAsync(IReadOnlyCollection<string> supported, int limit, CancellationToken cancellationToken);

    /// <summary>Reads a bounded page of operational metadata in reverse queue order.</summary>
    Task<IReadOnlyList<NotificationOutboxRecord>> SearchAsync(NotificationOutboxQuery query, CancellationToken cancellationToken);

    /// <summary>Counts metadata rows with the same filters as the search.</summary>
    Task<long> CountAsync(NotificationOutboxQuery query, CancellationToken cancellationToken);

    /// <summary>Changes delivery state if the original revision still owns it.</summary>
    Task<bool> TryWriteAsync(NotificationOutboxRecord row, Guid revision, Guid? requiredLeaseToken, CancellationToken cancellationToken);

    /// <summary>Reads bounded maintenance candidates for the selected operation.</summary>
    Task<IReadOnlyList<NotificationOutboxRecord>> SelectMaintenanceAsync(NotificationMaintenanceKind kind, DateTimeOffset cutoff, int limit,
        CancellationToken cancellationToken, IReadOnlyCollection<string> supported = null);

    /// <summary>Deletes an archived row and its payload if the revision still matches.</summary>
    Task<bool> PurgeAsync(Guid id, Guid revision, CancellationToken cancellationToken);

    /// <summary>Reads authoritative UTC time for this store.</summary>
    Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken);
}

/// <summary>Stores serialized message fields and opaque binary parts independently.</summary>
/// <example><code>var payload = new NotificationPayload(json, [attachment]);</code></example>
/// <param name="Data">The serialized transport message.</param>
/// <param name="Parts">The binary parts in message order.</param>
public sealed record NotificationPayload(byte[] Data, IReadOnlyList<byte[]> Parts);

/// <summary>Filters the metadata-only notification history.</summary>
/// <example><code>var query = new NotificationOutboxQuery(TypeKey: "email");</code></example>
/// <param name="TypeKey">An exact registered type key.</param>
/// <param name="State">A delivery state filter.</param>
/// <param name="Archived">The archive filter, or null for both.</param>
/// <param name="From">The minimum queued timestamp.</param>
/// <param name="Until">The exclusive maximum queued timestamp.</param>
/// <param name="Summary">A substring of the safe summary.</param>
/// <param name="Before">The continuation or restored boundary queue timestamp.</param>
/// <param name="BeforeId">The continuation or restored boundary notification ID.</param>
/// <param name="Limit">Maximum number of records to return.</param>
public sealed record NotificationOutboxQuery(
    string TypeKey = null, NotificationDeliveryState? State = null, bool? Archived = false,
    DateTimeOffset? From = null, DateTimeOffset? Until = null, string Summary = null, DateTimeOffset? Before = null,
    Guid? BeforeId = null, int Limit = 50)
{
    /// <summary>Includes the boundary row when resuming the first page of a previously loaded history.</summary>
    /// <example><code>var restored = query with { IncludeBefore = true };</code></example>
    public bool IncludeBefore { get; init; }
}

/// <summary>Identifies bounded maintenance work.</summary>
/// <example><code>var kind = NotificationMaintenanceKind.Recover;</code></example>
public enum NotificationMaintenanceKind
{
    /// <summary>Recover expired leases.</summary>
    Recover,
    /// <summary>Close pending notifications past their delivery deadline.</summary>
    Expire,
    /// <summary>Archive completed notifications.</summary>
    Archive,
    /// <summary>Purge already archived notifications.</summary>
    Purge
}
