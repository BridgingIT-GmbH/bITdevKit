// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;

using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore;

/// <summary>Commits bounded batches under independent writer and captured resource fences.</summary>
/// <typeparam name="TContext">The host context exposing the two metrics sets.</typeparam>
/// <example><code>await provider.WriteBatchAsync(batch, token);</code></example>
public sealed partial class EntityFrameworkMetricsStorageProvider<TContext>
{
    /// <inheritdoc />
    public Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default) => this.ExecuteAsync(async db =>
    {
        if (batch.WriterToken == Guid.Empty || batch.Records.Count > this.policies.BatchSize || batch.Records.Sum(record => record.AccountedBytes) > this.policies.BatchBytes
            || batch.Records.Any(record => !MetricsStorageIdentity.IsValid(record, this.policies) || record.Generation != batch.Generation || record.WriterRunId != batch.WriterRunId))
            return Result<MetricsStorageWriteResult>.Failure("invalid-batch");
        if (!await ActiveAsync(db, batch.Generation, cancellationToken).ConfigureAwait(false)) return Result<MetricsStorageWriteResult>.Failure("stale-fence");
        var serverNow = await ServerNowAsync(db, cancellationToken).ConfigureAwait(false);
        var writerId = MetricsStorageIdentity.RunStateId(batch.WriterRunId);
        var writer = await db.MetricsState.AsTracking().SingleOrDefaultAsync(row => row.Id == writerId, cancellationToken).ConfigureAwait(false);
        if (writer is null || writer.Generation != batch.Generation || writer.Token != batch.WriterToken || writer.LeaseExpiresAt <= serverNow)
            return Result<MetricsStorageWriteResult>.Failure("stale-fence");
        if (batch.Records.Any(record => record.CollectedByNodeId != writer.NodeId)) return Result<MetricsStorageWriteResult>.Failure("collector-node-mismatch");
        // Lock only this writer. The global row is read for visibility, never taken over by another run.
        db.Entry(writer).Property(row => row.ConcurrencyVersion).CurrentValue = Guid.NewGuid();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var resourceIds = batch.Records.Where(record => record.OwnershipKind == MetricsOwnershipKind.SharedResource)
            .Select(record => MetricsStorageIdentity.ResourceStateId(record.ResourceId)).Distinct().Order(StringComparer.Ordinal).ToArray();
        var leases = resourceIds.Length == 0 ? [] : await db.MetricsState.AsNoTracking().Where(row => resourceIds.Contains(row.Id))
            .Select(row => new LeaseHeader(row.Id, row.ResourceId, row.Generation, row.WriterRunId, row.Token, row.Fence, row.LeaseExpiresAt,
                row.ReferencedExpiresAt, row.KeepUntil, row.PendingRequestId, row.RequestedAt, row.RequestExpiresAt, row.CompletedRequestId, row.CompletedRequestAt, row.ConcurrencyVersion))
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var validLeases = new Dictionary<string, LeaseHeader>(StringComparer.Ordinal);
        foreach (var lease in leases.OrderBy(row => row.Id, StringComparer.Ordinal))
        {
            if (lease.Generation != batch.Generation || lease.RunId != batch.WriterRunId || lease.ExpiresAt <= serverNow) continue;
            if (!batch.Records.Any(record => record.ResourceId == lease.ResourceId && record.ResourceLeaseToken == lease.Token && record.ResourceLeaseFence == lease.Fence)) continue;
            var version = Guid.NewGuid();
            var locked = await db.MetricsState.Where(row => row.Id == lease.Id && row.ConcurrencyVersion == lease.Version)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ConcurrencyVersion, version), cancellationToken).ConfigureAwait(false);
            if (locked != 1) return Result<MetricsStorageWriteResult>.Failure("resource-concurrency");
            validLeases[lease.ResourceId] = lease with { Version = version };
        }

        var ids = batch.Records.Select(record => record.Id).Distinct().ToArray();
        var existing = await db.MetricsRecords.AsNoTracking().Where(row => ids.Contains(row.Id)).Select(row => new Existing(row.Id, row.WriterRunId, row.CaptureSequence, row.ResourceLeaseFence))
            .ToDictionaryAsync(row => row.Id, cancellationToken).ConfigureAwait(false);
        var tracked = new Dictionary<string, MetricsRecordEntity>(StringComparer.Ordinal);
        var accepted = new List<MetricsStorageRecord>(); var duplicates = 0; var expired = 0; var rejected = 0;
        var dataNow = this.clock.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var record in batch.Records)
        {
            if (record.ExpiresAt <= dataNow) { expired++; continue; }

            if (record.OwnershipKind == MetricsOwnershipKind.SharedResource && (!validLeases.TryGetValue(record.ResourceId, out var lease)
                || lease.Token != record.ResourceLeaseToken || lease.Fence != record.ResourceLeaseFence)) { rejected++; continue; }

            if (existing.TryGetValue(record.Id, out var previous))
            {
                if (record.Kind == MetricsStorageRecordKind.History) { duplicates++; continue; }

                if (previous.Fence > record.ResourceLeaseFence || previous.RunId == record.WriterRunId && previous.Sequence >= record.CaptureSequence) { rejected++; continue; }

                if (tracked.TryGetValue(record.Id, out var pending)) db.Entry(pending).CurrentValues.SetValues(new MetricsRecordEntity(record));
                else
                {
                    var entity = new MetricsRecordEntity(record); db.Attach(entity); db.Entry(entity).State = EntityState.Modified; tracked[record.Id] = entity;
                }
            }
            else
            {
                var entity = new MetricsRecordEntity(record); db.Add(entity); tracked[record.Id] = entity;
            }

            existing[record.Id] = new(record.Id, record.WriterRunId, record.CaptureSequence, record.ResourceLeaseFence);
            accepted.Add(record);
        }

        var referencedUntil = Math.Max(writer.ReferencedExpiresAt, accepted.Count == 0 ? 0 : accepted.Max(record => record.ExpiresAt));
        var writerNext = writer.ToRecord() with { ReferencedExpiresAt = referencedUntil, LastSeenAt = serverNow,
            KeepUntil = checked(serverNow + (long)this.policies.Retention.TotalMilliseconds), ConcurrencyVersion = Guid.NewGuid() };

        db.Entry(writer).CurrentValues.SetValues(new MetricsStateEntity(writerNext));
        foreach (var group in accepted.Where(record => record.OwnershipKind == MetricsOwnershipKind.SharedResource).GroupBy(record => record.ResourceId))
        {
            var lease = validLeases[group.Key];
            var reference = Math.Max(lease.ReferencedUntil, group.Max(record => record.ExpiresAt));
            var complete = lease.PendingRequestId is { } pending && lease.RequestExpiresAt > serverNow && group.Any(record => record.CollectionRequestId == pending);
            var completedId = complete ? lease.PendingRequestId : lease.CompletedRequestId;
            var completedAt = complete ? serverNow : lease.CompletedRequestAt;
            var pendingId = complete ? null : lease.PendingRequestId;
            var requestedAt = complete ? null : lease.RequestedAt;
            var requestExpiresAt = complete ? null : lease.RequestExpiresAt;
            var metadataExpiresAt = Math.Max(Math.Max(reference, lease.ExpiresAt), Math.Max(lease.KeepUntil, requestExpiresAt ?? 0));
            var finalVersion = Guid.NewGuid();
            var updated = await db.MetricsState.Where(row => row.Id == lease.Id && row.ConcurrencyVersion == lease.Version).ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.ReferencedExpiresAt, reference).SetProperty(row => row.MetadataExpiresAt, metadataExpiresAt)
                .SetProperty(row => row.PendingRequestId, pendingId).SetProperty(row => row.RequestedAt, requestedAt).SetProperty(row => row.RequestExpiresAt, requestExpiresAt)
                .SetProperty(row => row.CompletedRequestId, completedId).SetProperty(row => row.CompletedRequestAt, completedAt)
                .SetProperty(row => row.ConcurrencyVersion, finalVersion), cancellationToken).ConfigureAwait(false);
            if (updated != 1) return Result<MetricsStorageWriteResult>.Failure("resource-concurrency");
        }

        if (await WriteSqlServerRecordsAsync(db, tracked.Values, cancellationToken).ConfigureAwait(false))
        {
            foreach (var entity in tracked.Values) db.Entry(entity).State = EntityState.Detached;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Result<MetricsStorageWriteResult>.Success(new(accepted.Count, duplicates, expired, rejected));
    }, true, cancellationToken);

    private sealed record Existing(string Id, Guid RunId, long Sequence, long Fence);

    private sealed record LeaseHeader(string Id, string ResourceId, long Generation, Guid RunId, Guid Token, long Fence, long ExpiresAt,
        long ReferencedUntil, long KeepUntil, Guid? PendingRequestId, long? RequestedAt, long? RequestExpiresAt, Guid? CompletedRequestId, long? CompletedRequestAt, Guid Version);
}
