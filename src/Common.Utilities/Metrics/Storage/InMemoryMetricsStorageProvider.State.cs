// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Implements local indexed coordination in the same bounded memory owner as observations.</summary>
/// <example><code>var metadata = await provider.ReadStatesAsync(query, token);</code></example>
public sealed partial class InMemoryMetricsStorageProvider
{
    private static readonly IComparer<(MetricsStorageStateKind Kind, string Key, string Id)> StateOrder = Comparer<(MetricsStorageStateKind Kind, string Key, string Id)>.Create((a, b) =>
        a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) : CompareStrings(a.Key, b.Key, a.Id, b.Id));
    private static readonly IComparer<(long ExpiresAt, string Id)> StateExpiryOrder = Comparer<(long ExpiresAt, string Id)>.Create((a, b) => Compare(a.ExpiresAt, b.ExpiresAt, a.Id, b.Id));
    private readonly Dictionary<string, MetricsStorageState> states = new(StringComparer.Ordinal);
    private readonly SortedSet<(MetricsStorageStateKind Kind, string Key, string Id)> stateCatalog = new(StateOrder);
    private readonly SortedSet<(long ExpiresAt, string Id)> stateExpiry = new(StateExpiryOrder);
    private readonly Dictionary<(long Generation, string Source, string Selector), SortedSet<MetricsStorageRecord>> ownerCheckpoints = [];

    /// <inheritdoc />
    public MetricsStorageCapabilities Capabilities { get; } = new("process", false, false);

    /// <inheritdoc />
    public Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Done(Result<long>.Success(this.clock.GetUtcNow().ToUnixTimeMilliseconds()));
    }

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!MetricsStorageIdentity.IsKey(key)) return Done(Result<MetricsStorageState>.Failure("invalid-state-key"));
        lock (this.gate) return Done(Result<MetricsStorageState>.Success(this.states.GetValueOrDefault(key)));
    }

    /// <inheritdoc />
    public Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!MetricsStorageIdentity.IsValidState(next, this.policies)) return Done(Result<bool>.Failure("invalid-state"));
        lock (this.gate)
        {
            var previous = this.states.GetValueOrDefault(next.Id);
            if (expectedVersion is null ? previous is not null : previous?.ConcurrencyVersion != expectedVersion) return Done(Result<bool>.Success(false));
            var delta = StateBytes(next) - (previous is null ? 0 : StateBytes(previous));
            for (var index = 0; this.bytes + delta > this.policies.MemoryMaximumBytes && index < this.policies.BatchSize; index++)
            {
                var oldest = this.historyExpiry.Min ?? this.expiry.Min;
                if (oldest is null) break;
                this.Evict(oldest);
            }

            if (this.bytes + delta > this.policies.MemoryMaximumBytes) return Done(Result<bool>.Failure("metrics-state-capacity"));
            this.ReplaceState(next);
            return Done(Result<bool>.Success(true));
        }
    }

    /// <inheritdoc />
    public Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!MetricsStorageIdentity.IsValidQuery(query, this.policies)) return Done(Result<MetricsStorageStatePage>.Failure("invalid-query"));
        try
        {
            var cursor = MetricsStorageIdentity.DecodeStateCursor(query);
            var prefix = query.NodeId is not null ? query.NodeId + ":" : query.Feature is not null ? query.Feature + ":" : string.Empty;
            var lower = (query.Kind, cursor?.CatalogKey ?? prefix, cursor is null ? string.Empty : cursor.Id + "\0");
            var upper = (query.Kind, prefix + "~", "~");
            lock (this.gate)
            {
                var rows = new List<MetricsStorageState>();
                var candidates = new List<MetricsStorageState>(query.Take + 1);
                foreach (var entry in this.stateCatalog.GetViewBetween(lower, upper))
                {
                    candidates.Add(this.states[entry.Id]);
                    if (candidates.Count == query.Take + 1) break;
                }

                long bytes = 0; var examined = 0; MetricsStorageState last = null;
                foreach (var row in candidates.Take(query.Take))
                {
                    if (row.MetadataExpiresAt > query.Now && bytes + StateBytes(row) > this.policies.ReadPageBytes) break;
                    last = row; examined++;
                    if (row.MetadataExpiresAt > query.Now) { rows.Add(row); bytes += StateBytes(row); }
                }

                return Done(Result<MetricsStorageStatePage>.Success(new(rows, last is null ? null : MetricsStorageIdentity.EncodeStateCursor(query, last), candidates.Count > examined, examined)));
            }
        }
        catch (ArgumentException) { return Done(Result<MetricsStorageStatePage>.Failure("invalid-cursor")); }
    }

    private bool WriterAdmitted(MetricsStorageBatch batch, long now) => batch.WriterToken != Guid.Empty && this.state?.Generation == batch.Generation
        && this.states.TryGetValue(MetricsStorageIdentity.RunStateId(batch.WriterRunId), out var writer) && writer.Generation == batch.Generation
        && writer.Token == batch.WriterToken && writer.LeaseExpiresAt > now;

    private bool ResourceAdmitted(MetricsStorageRecord record, long now) => record.OwnershipKind != MetricsOwnershipKind.SharedResource
        || this.states.TryGetValue(MetricsStorageIdentity.ResourceStateId(record.ResourceId), out var lease) && lease.Generation == record.Generation
        && lease.WriterRunId == record.WriterRunId && lease.Token == record.ResourceLeaseToken && lease.Fence == record.ResourceLeaseFence && lease.LeaseExpiresAt > now;

    private void ReferenceMetadata(MetricsStorageRecord record, long now)
    {
        var writer = this.states[MetricsStorageIdentity.RunStateId(record.WriterRunId)];
        if (record.ExpiresAt > writer.ReferencedExpiresAt || writer.LastSeenAt != now) this.ReplaceState(writer with { ReferencedExpiresAt = Math.Max(writer.ReferencedExpiresAt, record.ExpiresAt), LastSeenAt = now,
            KeepUntil = checked(now + (long)this.policies.Retention.TotalMilliseconds), ConcurrencyVersion = Guid.NewGuid() });
        if (record.OwnershipKind != MetricsOwnershipKind.SharedResource) return;
        var lease = this.states[MetricsStorageIdentity.ResourceStateId(record.ResourceId)];
        var completed = record.CollectionRequestId is { } request && request == lease.PendingRequestId && lease.RequestExpiresAt > now;
        this.ReplaceState(lease with { ReferencedExpiresAt = Math.Max(lease.ReferencedExpiresAt, record.ExpiresAt),
            CompletedRequestId = completed ? record.CollectionRequestId : lease.CompletedRequestId,
            CompletedRequestAt = completed ? now : lease.CompletedRequestAt,
            PendingRequestId = completed ? null : lease.PendingRequestId,
            RequestedAt = completed ? null : lease.RequestedAt, RequestExpiresAt = completed ? null : lease.RequestExpiresAt,
            ConcurrencyVersion = Guid.NewGuid() });
    }

    private void ReplaceState(MetricsStorageState next)
    {
        if (this.states.TryGetValue(next.Id, out var previous))
        {
            this.stateCatalog.Remove((previous.Kind, previous.CatalogKey, previous.Id)); this.stateExpiry.Remove((previous.MetadataExpiresAt, previous.Id));
            this.bytes -= StateBytes(previous);
        }

        this.states[next.Id] = next; this.bytes += StateBytes(next);
        this.stateCatalog.Add((next.Kind, next.CatalogKey, next.Id)); this.stateExpiry.Add((next.MetadataExpiresAt, next.Id));
        if (next.Kind == MetricsStorageStateKind.Global) this.state = next;
    }

    private int SweepMetadata(long now, int take, out bool more)
    {
        var candidates = new List<(long ExpiresAt, string Id)>();
        foreach (var entry in this.stateExpiry.GetViewBetween((long.MinValue, string.Empty), (now, "~")))
        {
            candidates.Add(entry);
            if (candidates.Count == take + 1) break;
        }

        foreach (var entry in candidates.Take(take))
        {
            var row = this.states[entry.Id]; this.states.Remove(entry.Id); this.bytes -= StateBytes(row);
            this.stateCatalog.Remove((row.Kind, row.CatalogKey, row.Id)); this.stateExpiry.Remove(entry);
        }

        more = candidates.Count > take;
        return Math.Min(candidates.Count, take);
    }

    private static long StateBytes(MetricsStorageState row) => MetricsStorageRecord.HeaderBytes + (row.MetadataBytes * 2L);
}
