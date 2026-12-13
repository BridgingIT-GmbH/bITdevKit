// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Buffers;
using System.IO.Compression;
using System.Text;

/// <summary>Retains records with exact stream, checkpoint, expiry, and generation indexes.</summary>
/// <example><code>var store = new InMemoryMetricsStorageProvider(new MetricsStorageOptions());</code></example>
public sealed partial class InMemoryMetricsStorageProvider(MetricsStorageOptions options, TimeProvider timeProvider = null) : IMetricsStorageProvider, IMetricsStorageStateStore
{
    private readonly MetricsStorageOptions policies = options.Freeze();
    private static readonly IComparer<MetricsStorageRecord> HistoryOrder = Comparer<MetricsStorageRecord>.Create((a, b) => Compare(a.ObservedAt, b.ObservedAt, a.Id, b.Id));
    private static readonly IComparer<MetricsStorageRecord> SourceOrder = Comparer<MetricsStorageRecord>.Create((a, b) => CompareStrings(a.StreamKey, b.StreamKey, a.Id, b.Id));
    private static readonly IComparer<MetricsStorageRecord> ExpiryOrder = Comparer<MetricsStorageRecord>.Create((a, b) => Compare(a.ExpiresAt, b.ExpiresAt, a.Id, b.Id));
    private static readonly IComparer<MetricsStorageRecord> GenerationOrder = Comparer<MetricsStorageRecord>.Create((a, b) => Compare(a.Generation, b.Generation, a.Id, b.Id));
    private readonly object gate = new();
    private readonly Dictionary<string, MetricsStorageRecord> records = new(StringComparer.Ordinal);
    private readonly Dictionary<(long Generation, string Stream), SortedSet<MetricsStorageRecord>> histories = [];
    private readonly Dictionary<(long Generation, string Source), SortedSet<MetricsStorageRecord>> checkpoints = [];
    private readonly SortedSet<MetricsStorageRecord> expiry = new(ExpiryOrder);
    private readonly SortedSet<MetricsStorageRecord> generations = new(GenerationOrder);
    private readonly SortedSet<MetricsStorageRecord> historyExpiry = new(ExpiryOrder);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private MetricsStorageState state;
    private long bytes;
    private long evicted;
    private long evictionGeneration;
    private long overflowUntil = long.MinValue;
    private readonly Dictionary<string, (long First, long Last)> evictions = new(StringComparer.Ordinal);
    private int lastQueryCandidateVisits;

    /// <summary>Gets the actual retained primary-index record count without enumeration.</summary>
    /// <example><code>var rows = store.RetainedRecordCount;</code></example>
    public int RetainedRecordCount { get { lock (this.gate) return this.records.Count; } }

    /// <summary>Gets conservative retained envelope and index accounting.</summary>
    /// <example><code>var bytes = store.AccountedRetainedBytes;</code></example>
    public long AccountedRetainedBytes { get { lock (this.gate) return this.bytes; } }

    /// <summary>Gets candidates visited by the most recent indexed read, excluding tree descent.</summary>
    /// <example><code>var examined = store.LastQueryCandidateVisits;</code></example>
    public int LastQueryCandidateVisits => Volatile.Read(ref this.lastQueryCandidateVisits);

    /// <summary>Gets the number of records evicted by configured memory capacity.</summary>
    /// <example><code>var dropped = store.EvictedRecords;</code></example>
    public long EvictedRecords { get { lock (this.gate) return this.evicted; } }

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default) =>
        new MetricsStorageProtocol(this, this.policies).OpenAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            if (!this.WriterAdmitted(batch, this.clock.GetUtcNow().ToUnixTimeMilliseconds())) return Done(Result<MetricsStorageWriteResult>.Failure("stale-fence"));
            if (batch.Records.Count > this.policies.BatchSize || batch.Records.Sum(r => r.AccountedBytes) > this.policies.BatchBytes || batch.Records.Any(r => !MetricsStorageIdentity.IsValid(r, options) || r.Generation != batch.Generation || r.WriterRunId != batch.WriterRunId || r.CollectedByNodeId != this.states[MetricsStorageIdentity.RunStateId(batch.WriterRunId)].NodeId)) return Done(Result<MetricsStorageWriteResult>.Failure("invalid-batch"));
            var accepted = 0; var duplicates = 0; var expired = 0; var rejected = 0;
            var now = this.clock.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var record in batch.Records)
            {
                if (record.ExpiresAt <= now) { expired++; continue; }

                if (!this.ResourceAdmitted(record, now)) { rejected++; continue; }

                if (this.records.TryGetValue(record.Id, out var previous))
                {
                    if (record.Kind == MetricsStorageRecordKind.History) { duplicates++; continue; }

                    if (previous.WriterRunId == record.WriterRunId && previous.CaptureSequence >= record.CaptureSequence) { rejected++; continue; }

                    this.Remove(previous);
                }

                this.Add(record); this.ReferenceMetadata(record, now); accepted++;
            }

            while (this.records.Count > this.policies.MemoryMaximumRecords || this.bytes > this.policies.MemoryMaximumBytes)
            {
                var oldest = this.generations.Min?.Generation < this.state.Generation ? this.generations.Min : this.historyExpiry.Min ?? this.expiry.Min;
                if (oldest is null) break;
                this.Evict(oldest);
            }

            return Done(Result<MetricsStorageWriteResult>.Success(new(accepted, duplicates, expired, rejected)));
        }
    }

    /// <inheritdoc />
    public Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            Volatile.Write(ref this.lastQueryCandidateVisits, 0);
            if (!this.Readable(query.Generation, query.Take) || !MetricsStorageIdentity.IsValidQuery(query, this.policies)) return Done(Result<MetricsStoragePage>.Failure("invalid-query"));
            try
            {
                if (query.RunId is { } selectedRun && query.NodeId is not null && this.states.GetValueOrDefault(MetricsStorageIdentity.RunStateId(selectedRun))?.NodeId != query.NodeId)
                    return Done(Empty());
                var binding = MetricsStorageIdentity.CheckpointBinding(query);
                var cursor = MetricsStorageIdentity.DecodeCursor(query.Cursor, binding);
                var selector = MetricsStorageIdentity.CheckpointSelector(query);
                var index = selector.Length == 0 ? this.checkpoints.GetValueOrDefault((query.Generation, query.SourceKey))
                    : this.ownerCheckpoints.GetValueOrDefault((query.Generation, query.SourceKey, selector));
                if (index is null) return Done(Empty());
                var lower = new MetricsStorageRecord { StreamKey = cursor is null ? string.Empty : cursor.StreamKey + "\0", Id = string.Empty };

                var upper = new MetricsStorageRecord { StreamKey = "~", Id = "~" };

                var candidates = ReadCandidates(index.GetViewBetween(lower, upper), query.Take + 1);
                Volatile.Write(ref this.lastQueryCandidateVisits, candidates.Length);
                return Done(Result<MetricsStoragePage>.Success(this.Page(candidates, query.Take, query.Now, query.RemainingBytes, binding)));
            }
            catch (ArgumentException) { return Done(Result<MetricsStoragePage>.Failure("invalid-cursor")); }
        }
    }

    /// <inheritdoc />
    public Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            Volatile.Write(ref this.lastQueryCandidateVisits, 0);
            if (!this.Readable(query.Generation, query.Take) || !MetricsStorageIdentity.IsKey(query.StreamKey) || query.From > query.To) return Done(Result<MetricsStoragePage>.Failure("invalid-query"));
            try
            {
                var binding = MetricsStorageIdentity.Binding(query.Generation, query.StreamKey, query.From, query.To);
                var cursor = MetricsStorageIdentity.DecodeCursor(query.Cursor, binding);
                var from = query.From ?? long.MinValue;
                var limited = this.evictionGeneration == query.Generation && (this.overflowUntil >= from ||
                    this.evictions.TryGetValue(query.StreamKey, out var lost) && lost.Last >= from && lost.First <= (query.To ?? long.MaxValue));
                if (!this.histories.TryGetValue((query.Generation, query.StreamKey), out var index))
                    return Done(Result<MetricsStoragePage>.Success(new([], null, false, 0) { CapacityLimited = limited }));
                var lower = new MetricsStorageRecord { ObservedAt = query.From ?? long.MinValue, Id = string.Empty };

                var upper = new MetricsStorageRecord { ObservedAt = Math.Min(query.To ?? long.MaxValue, cursor?.ObservedAt ?? long.MaxValue), Id = "~" };

                if (cursor is not null && upper.ObservedAt == cursor.ObservedAt)
                {
                    var previousId = PreviousId(cursor.Id);
                    upper = upper with { ObservedAt = previousId is null ? upper.ObservedAt - 1 : upper.ObservedAt, Id = previousId ?? "~" };
                }

                if (lower.ObservedAt > upper.ObservedAt) return Done(Empty());
                var candidates = ReadCandidates(index.GetViewBetween(lower, upper).Reverse(), query.Take + 1);
                Volatile.Write(ref this.lastQueryCandidateVisits, candidates.Length);
                return Done(Result<MetricsStoragePage>.Success(this.Page(candidates, query.Take, query.Now, query.RemainingBytes, binding) with { CapacityLimited = limited }));
            }
            catch (ArgumentException) { return Done(Result<MetricsStoragePage>.Failure("invalid-cursor")); }
        }
    }

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default) =>
        new MetricsStorageProtocol(this, this.policies).ClearAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            if (request.Take < 1 || request.Take > this.policies.SweepBatchSize || this.state?.Generation != request.Generation) return Done(Result<MetricsStorageSweepResult>.Failure("invalid-query"));
            var metadataDeleted = this.SweepMetadata(request.Now, Math.Max(1, request.Take / 4), out var metadataMore);
            var recordTake = request.Take - metadataDeleted;
            var index = request.Retired ? this.generations : this.expiry;
            var bound = new MetricsStorageRecord { Generation = request.Generation - 1, ExpiresAt = request.Now, Id = "~" };

            var candidates = ReadCandidates(index.GetViewBetween(new() { Generation = long.MinValue, ExpiresAt = long.MinValue, Id = string.Empty }, bound), recordTake + 1);
            foreach (var record in candidates.Take(recordTake)) this.Remove(record);
            return Done(Result<MetricsStorageSweepResult>.Success(new(Math.Min(candidates.Length, recordTake), candidates.Length > recordTake || metadataMore, metadataDeleted)));
        }
    }

    private static MetricsStorageRecord[] ReadCandidates(IEnumerable<MetricsStorageRecord> source, int take)
    {
        // Avoid ICollection.Count optimizations that can traverse an entire sorted subset.
        var result = new List<MetricsStorageRecord>(take);
        foreach (var record in source)
        {
            result.Add(record);
            if (result.Count == take) break;
        }

        return result.ToArray();
    }

    private void Add(MetricsStorageRecord record)
    {
        record = new StoredRecord(record);
        this.records.Add(record.Id, record); this.expiry.Add(record); this.generations.Add(record); this.bytes += record.AccountedBytes;
        if (record.Kind == MetricsStorageRecordKind.History)
        {
            if (!this.histories.TryGetValue((record.Generation, record.StreamKey), out var index)) this.histories[(record.Generation, record.StreamKey)] = index = new(HistoryOrder);
            index.Add(record); this.historyExpiry.Add(record);
        }
        else
        {
            if (!this.checkpoints.TryGetValue((record.Generation, record.SourceKey), out var index)) this.checkpoints[(record.Generation, record.SourceKey)] = index = new(SourceOrder);
            index.Add(record);
            foreach (var selector in MetricsStorageIdentity.CheckpointSelectors(record))
            {
                var key = (record.Generation, record.SourceKey, selector);
                if (!this.ownerCheckpoints.TryGetValue(key, out var selected)) this.ownerCheckpoints[key] = selected = new(SourceOrder);
                selected.Add(record);
            }
        }
    }

    private void Evict(MetricsStorageRecord record)
    {
        this.Remove(record);
        this.evicted++;
        if (record.Generation != this.state.Generation || record.Kind != MetricsStorageRecordKind.History) return;
        if (record.Generation != this.evictionGeneration)
        {
            this.evictions.Clear();
            this.evictionGeneration = record.Generation;
            this.overflowUntil = long.MinValue;
        }

        // Bound the loss index independently of historical series churn.
        if (this.evictions.TryGetValue(record.StreamKey, out var lost))
            this.evictions[record.StreamKey] = (Math.Min(lost.First, record.ObservedAt), Math.Max(lost.Last, record.ObservedAt));
        else if (this.evictions.Count < Math.Min(2048, this.policies.MemoryMaximumRecords))
            this.evictions.Add(record.StreamKey, (record.ObservedAt, record.ObservedAt));
        else this.overflowUntil = Math.Max(this.overflowUntil, record.ObservedAt);
    }

    private void Remove(MetricsStorageRecord record)
    {
        this.records.Remove(record.Id); this.expiry.Remove(record); this.generations.Remove(record); this.bytes -= record.AccountedBytes;
        if (record.Kind == MetricsStorageRecordKind.History)
        {
            this.historyExpiry.Remove(record);
            var key = (record.Generation, record.StreamKey); var index = this.histories[key]; index.Remove(record); if (index.Count == 0) this.histories.Remove(key);
        }
        else
        {
            var key = (record.Generation, record.SourceKey); var index = this.checkpoints[key]; index.Remove(record); if (index.Count == 0) this.checkpoints.Remove(key);
            foreach (var selector in MetricsStorageIdentity.CheckpointSelectors(record))
            {
                var selectedKey = (record.Generation, record.SourceKey, selector);
                var selected = this.ownerCheckpoints[selectedKey]; selected.Remove(record);
                if (selected.Count == 0) this.ownerCheckpoints.Remove(selectedKey);
            }
        }
    }

    private MetricsStoragePage Page(MetricsStorageRecord[] candidates, int take, long now, long remainingBytes, string binding)
    {
        var records = new List<MetricsStorageRecord>(); long bytes = 0; var examined = 0; MetricsStorageRecord last = null;
        var budgetLimited = false;
        foreach (var record in candidates.Take(take))
        {
            if (record.ExpiresAt > now && bytes + record.AccountedBytes > this.policies.ReadPageBytes) break;
            if (record.ExpiresAt > now && bytes + record.AccountedBytes > remainingBytes)
            {
                budgetLimited = true;
                break;
            }

            last = record; examined++;
            if (record.ExpiresAt > now) { records.Add(((StoredRecord)record).Detach()); bytes += record.AccountedBytes; }
        }

        return new(records.ToArray(), last is null ? null : MetricsStorageIdentity.EncodeCursor(binding, last), candidates.Length > examined, examined) { BudgetLimited = budgetLimited };
    }

    private sealed record StoredRecord : MetricsStorageRecord
    {
        private readonly byte[] content;
        private readonly bool compressed;

        public StoredRecord(MetricsStorageRecord record) : base(record)
        {
            var utf8 = Encoding.UTF8.GetBytes(record.PayloadJson);
            var buffer = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(utf8.Length));
            try
            {
                this.compressed = BrotliEncoder.TryCompress(utf8, buffer, out var written, quality: 1, window: 10) && written < utf8.Length;
                this.content = this.compressed ? buffer.AsSpan(0, written).ToArray() : utf8;
                this.PayloadJson = string.Empty;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        public MetricsStorageRecord Detach()
        {
            if (!this.compressed) return this with { PayloadJson = Encoding.UTF8.GetString(this.content) };

            var buffer = ArrayPool<byte>.Shared.Rent(this.PayloadBytes);
            try
            {
                if (!BrotliDecoder.TryDecompress(this.content, buffer.AsSpan(0, this.PayloadBytes), out var written) || written != this.PayloadBytes)
                    throw new InvalidOperationException("Invalid retained metrics payload.");
                return this with { PayloadJson = Encoding.UTF8.GetString(buffer, 0, written) };
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }

    private static string PreviousId(string id)
    {
        var characters = id.ToCharArray();
        for (var index = characters.Length - 1; index >= 0; index--)
        {
            var digit = "0123456789abcdef".IndexOf(characters[index]);
            if (digit == 0) { characters[index] = 'f'; continue; }

            characters[index] = "0123456789abcdef"[digit - 1];
            return new string(characters);
        }

        return null;
    }

    private bool Fenced(Guid run, long generation) => this.state?.WriterRunId == run && this.state.Generation == generation;
    private bool Readable(long generation, int take) => this.state?.Generation == generation && take > 0 && take <= this.policies.ReadPageSize;
    private static Result<MetricsStoragePage> Empty() => Result<MetricsStoragePage>.Success(new([], null, false, 0));
    private static Task<T> Done<T>(T value) => Task.FromResult(value);
    private static int Compare(long a, long b, string x, string y) => a != b ? a.CompareTo(b) : string.CompareOrdinal(x, y);
    private static int CompareStrings(string a, string b, string x, string y) => string.CompareOrdinal(a, b) is var order && order != 0 ? order : string.CompareOrdinal(x, y);
}
