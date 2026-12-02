namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Keeps notification metadata and payloads in the current host for tests and local development.</summary>
/// <example><code>notifications.WithInMemoryOutbox();</code></example>
/// <param name="clock">The clock used for eligibility and lease expiration.</param>
public sealed class InMemoryNotificationOutboxStore(TimeProvider clock = null) : INotificationOutboxStore
{
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, (NotificationOutboxRecord Record, NotificationPayload Payload)> entries = [];

    /// <inheritdoc />
    public Task<Result<NotificationReceipt>> AdmitAsync(NotificationOutboxRecord record, NotificationPayload payload, CancellationToken cancellationToken) =>
        this.AccessAsync(() =>
        {
            if (this.entries.TryGetValue(record.Id, out var existing))
                return NotificationOutboxOperations.Duplicate(existing.Record, record.TypeKey, record.Fingerprint, record);

            record.QueuedAt = this.clock.GetUtcNow();
            record.NextAttemptAt = record.NextAttemptAt > record.QueuedAt ? record.NextAttemptAt : record.QueuedAt;
            this.entries.Add(record.Id, (record.Copy(), CopyPayload(payload)));
            return Result<NotificationReceipt>.Success(new(record.Id, record.QueuedAt));
        }, cancellationToken);

    /// <inheritdoc />
    public Task<NotificationOutboxRecord> FindAsync(Guid id, CancellationToken cancellationToken) =>
        this.AccessAsync(() => this.entries.TryGetValue(id, out var entry) ? entry.Record.Copy() : null, cancellationToken);

    /// <inheritdoc />
    public async Task<NotificationPayload> LoadPayloadAsync(Guid id, CancellationToken cancellationToken)
    {
        var payload = await this.AccessAsync(() => this.entries.TryGetValue(id, out var entry) ? entry.Payload : null, cancellationToken);
        return payload is null ? null : CopyPayload(payload);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<NotificationOutboxRecord>> SelectDueAsync(IReadOnlyCollection<string> supported, int limit,
        CancellationToken cancellationToken) =>
        this.AccessAsync<IReadOnlyList<NotificationOutboxRecord>>(() =>
        {
            var now = this.clock.GetUtcNow();
            return this.entries.Values.Select(entry => entry.Record)
                .Where(row => IsDue(row, now) && supported.Contains(row.DeliveryKey))
                .OrderBy(row => row.QueuedAt).ThenBy(row => row.Id).Take(limit).Select(row => row.Copy()).ToArray();
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<NotificationOutboxRecord>> SearchAsync(NotificationOutboxQuery query, CancellationToken cancellationToken) =>
        this.AccessAsync<IReadOnlyList<NotificationOutboxRecord>>(() =>
        {
            var rows = this.Filter(query);
            if (query.Before is { } before && query.BeforeId is { } id)
                rows = rows.Where(row => row.QueuedAt < before || row.QueuedAt == before &&
                    (row.Id.CompareTo(id) < 0 || query.IncludeBefore && row.Id == id));

            return rows.OrderByDescending(row => row.QueuedAt).ThenByDescending(row => row.Id)
                .Take(Math.Clamp(query.Limit, 1, 200)).Select(row => row.Copy()).ToArray();
        }, cancellationToken);

    /// <inheritdoc />
    public Task<long> CountAsync(NotificationOutboxQuery query, CancellationToken cancellationToken) =>
        this.AccessAsync(() => this.Filter(query).LongCount(), cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryWriteAsync(NotificationOutboxRecord row, Guid revision, Guid? requiredLeaseToken,
        CancellationToken cancellationToken) =>
        this.AccessAsync(() =>
        {
            if (!this.entries.TryGetValue(row.Id, out var entry) || entry.Record.Revision != revision) return false;

            var current = entry.Record;
            var now = this.clock.GetUtcNow();
            if (requiredLeaseToken is { } token)
            {
                if (current.LeaseToken != token || !(current.LeaseExpiresAt > now)) return false;
                if (row.State == NotificationDeliveryState.Leased && row.AttemptStartedAt.HasValue &&
                    !current.AttemptStartedAt.HasValue && current.ExpiresAt <= now) return false;
            }
            else if (current.LeaseExpiresAt > now || (row.State == NotificationDeliveryState.Leased && !IsDue(current, now)))
            {
                return false;
            }

            row.Revision = Guid.NewGuid();
            this.entries[row.Id] = (row.Copy(), entry.Payload);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<NotificationOutboxRecord>> SelectMaintenanceAsync(NotificationMaintenanceKind kind, DateTimeOffset cutoff, int limit,
        CancellationToken cancellationToken, IReadOnlyCollection<string> supported = null) =>
        this.AccessAsync<IReadOnlyList<NotificationOutboxRecord>>(() =>
        {
            Func<NotificationOutboxRecord, DateTimeOffset?> dueAt = kind switch
            {
                NotificationMaintenanceKind.Recover => row => row.ArchivedAt is null && row.State == NotificationDeliveryState.Leased ? row.LeaseExpiresAt : null,
                NotificationMaintenanceKind.Expire => row => row.ArchivedAt is null && row.State == NotificationDeliveryState.Pending ? row.ExpiresAt : null,
                NotificationMaintenanceKind.Archive => row => row.ArchivedAt is null && NotificationOutboxOperations.IsComplete(row.State) ? row.CompletedAt : null,
                NotificationMaintenanceKind.Purge => row => row.ArchivedAt,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };

            return this.entries.Values.Select(entry => entry.Record)
                .Where(row => supported is null || supported.Contains(row.DeliveryKey))
                .Select(row => (Row: row, DueAt: dueAt(row)))
                .Where(candidate => candidate.DueAt <= cutoff)
                .OrderBy(candidate => candidate.DueAt).ThenBy(candidate => candidate.Row.Id)
                .Take(limit).Select(candidate => candidate.Row.Copy()).ToArray();
        }, cancellationToken);

    /// <inheritdoc />
    public Task<bool> PurgeAsync(Guid id, Guid revision, CancellationToken cancellationToken) =>
        this.AccessAsync(() => this.entries.TryGetValue(id, out var entry) && entry.Record.ArchivedAt.HasValue &&
            entry.Record.Revision == revision && this.entries.Remove(id), cancellationToken);

    /// <inheritdoc />
    public Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(this.clock.GetUtcNow());
    }

    private Task<T> AccessAsync<T>(Func<T> access, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(access());
        }
    }

    private IEnumerable<NotificationOutboxRecord> Filter(NotificationOutboxQuery query) =>
        this.entries.Values.Select(entry => entry.Record).Where(row =>
            (string.IsNullOrEmpty(query.TypeKey) || row.TypeKey == query.TypeKey) &&
            (!query.State.HasValue || row.State == query.State) &&
            (!query.Archived.HasValue || row.ArchivedAt.HasValue == query.Archived) &&
            (!query.From.HasValue || row.QueuedAt >= query.From) &&
            (!query.Until.HasValue || row.QueuedAt < query.Until) &&
            (string.IsNullOrEmpty(query.Summary) || row.Summary?.Contains(query.Summary, StringComparison.Ordinal) == true));

    private static bool IsDue(NotificationOutboxRecord row, DateTimeOffset now) =>
        row.ArchivedAt is null && row.State == NotificationDeliveryState.Pending &&
        row.NextAttemptAt <= now && (row.ExpiresAt is null || row.ExpiresAt > now);

    private static NotificationPayload CopyPayload(NotificationPayload payload) =>
        new(payload.Data.ToArray(), payload.Parts.Select(part => part.ToArray()).ToArray());
}
