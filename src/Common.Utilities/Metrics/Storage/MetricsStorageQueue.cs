// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Bounds queued, selected, and retrying immutable record ownership.</summary>
/// <param name="options">The configured resource ceilings.</param>
/// <param name="timeProvider">The local clock for queue admission times.</param>
/// <example><code>var queue = new MetricsStorageQueue(options, clock);</code></example>
public sealed class MetricsStorageQueue(MetricsStorageOptions options, TimeProvider timeProvider)
{
    private readonly object gate = new();
    private readonly LinkedList<Entry> pending = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> checkpoints = new(StringComparer.Ordinal);

    // Checkpoint replacements move to the back of the write queue but retain their place in admission order.
    private readonly LinkedList<DateTimeOffset> admissions = new();
    private readonly List<LinkedListNode<DateTimeOffset>> activeAdmissions = [];
    private IReadOnlyList<MetricsStorageRecord> active;
    private long activeBytes;
    private long bytes;
    private long dropped;
    private long expired;
    private long rejected;
    private readonly LinkedList<Entry> summaries = new();
    private long summaryLosses;

    /// <summary>Gets discarded derived records separately from losses of raw measurements.</summary>
    /// <example><code>var omitted = queue.SummaryLosses;</code></example>
    public long SummaryLosses { get { lock (this.gate) return this.summaryLosses; } }

    /// <summary>Checks whether all raw records preceding a new summary watermark have settled.</summary>
    /// <example><code>if (queue.RawDrained) CloseBuckets();</code></example>
    public bool RawDrained { get { lock (this.gate) return this.pending.Count == 0 && this.active == null; } }

    /// <summary>Charges derived work against the existing queue without displacing raw observations.</summary>
    /// <example><code>var accepted = queue.TryAddSummary(summary);</code></example>
    public bool TryAddSummary(MetricsStorageRecord record)
    {
        lock (this.gate)
        {
            if (record.SourceKey != MetricsHistorySummary.Source || record.Kind != MetricsStorageRecordKind.History ||
                !MetricsStorageIdentity.IsValid(record, options) || this.admissions.Count >= options.QueueCapacity ||
                this.bytes + record.AccountedBytes > options.QueueBytes || record.AccountedBytes > options.BatchBytes)
            {
                this.summaryLosses++;
                return false;
            }

            this.summaries.AddLast(new Entry(record, this.admissions.AddLast(timeProvider.GetUtcNow())));
            this.bytes += record.AccountedBytes;
            return true;
        }
    }

    /// <summary>Creates a queue that uses the system clock.</summary>
    /// <example><code>var queue = new MetricsStorageQueue(options);</code></example>
    public MetricsStorageQueue(MetricsStorageOptions options)
        : this(options, TimeProvider.System)
    {
    }

    /// <summary>Gets charged records, bytes, and observed data loss.</summary>
    /// <example><code>var status = queue.GetStatus();</code></example>
    public (int Count, long Bytes, long Dropped, long Expired, long Rejected, int InFlight, long InFlightBytes) GetStatus() =>
        this.GetStatus(out _);

    /// <summary>Gets the queue totals and oldest outstanding admission in one snapshot.</summary>
    /// <param name="oldestPendingAtUtc">The first outstanding admission, including retrying work, or null when empty.</param>
    /// <example><code>var status = queue.GetStatus(out var oldest);</code></example>
    public (int Count, long Bytes, long Dropped, long Expired, long Rejected, int InFlight, long InFlightBytes) GetStatus(out DateTimeOffset? oldestPendingAtUtc)
    {
        lock (this.gate)
        {
            oldestPendingAtUtc = this.admissions.First?.Value;
            return (this.admissions.Count, this.bytes, this.dropped, this.expired, this.rejected, this.activeAdmissions.Count, this.activeBytes);
        }
    }

    /// <summary>Admits immediately, evicting oldest pending ownership if required.</summary>
    /// <example><code>var admitted = queue.TryAdd(record);</code></example>
    public bool TryAdd(MetricsStorageRecord record, bool allowBootstrap = false)
    {
        lock (this.gate)
        {
            if (!MetricsStorageIdentity.IsValid(allowBootstrap && record.Generation == 0 && record.Kind == MetricsStorageRecordKind.History ? record with { Generation = 1 } : record, options))
            {
                this.dropped++;
                this.rejected++;
                return false;
            }

            LinkedListNode<DateTimeOffset> admission = null;
            if (record.Kind == MetricsStorageRecordKind.Checkpoint && this.checkpoints.TryGetValue(record.Id, out var previous))
            {
                admission = previous.Value.Admission;
                this.RemovePending(previous);
            }

            var additional = admission is null ? 1 : 0;
            while (this.summaries.First is { } summary &&
                (this.admissions.Count + additional > options.QueueCapacity || this.bytes + record.AccountedBytes > options.QueueBytes))
            {
                this.summaries.RemoveFirst();
                this.admissions.Remove(summary.Value.Admission);
                this.bytes -= summary.Value.Record.AccountedBytes;
                this.summaryLosses++;
            }

            while (this.pending.First is { } oldest &&
                (this.admissions.Count + additional > options.QueueCapacity || this.bytes + record.AccountedBytes > options.QueueBytes))
            {
                this.RemovePending(oldest);
                this.admissions.Remove(oldest.Value.Admission);
                this.dropped++;
            }

            if (this.admissions.Count + additional > options.QueueCapacity || this.bytes + record.AccountedBytes > options.QueueBytes)
            {
                if (admission is not null) this.admissions.Remove(admission);
                this.dropped++;
                this.rejected++;
                return false;
            }

            admission ??= this.admissions.AddLast(timeProvider.GetUtcNow());
            var node = this.pending.AddLast(new Entry(record, admission));
            if (record.Kind == MetricsStorageRecordKind.Checkpoint) this.checkpoints[record.Id] = node;
            this.bytes += record.AccountedBytes;
            return true;
        }
    }

    /// <summary>Selects or returns the same charged retry batch.</summary>
    /// <example><code>var records = queue.SelectBatch();</code></example>
    public IReadOnlyList<MetricsStorageRecord> SelectBatch()
    {
        lock (this.gate)
        {
            if (this.active is not null) return this.active;
            var result = new List<MetricsStorageRecord>();
            for (var node = this.pending.First; node is not null && result.Count < options.BatchSize;)
            {
                var next = node.Next;
                var record = node.Value.Record;
                if (record.Generation > 0)
                {
                    if (this.activeBytes + record.AccountedBytes > options.BatchBytes) break;
                    result.Add(record);
                    this.activeBytes += record.AccountedBytes;
                    this.activeAdmissions.Add(node.Value.Admission);
                    this.pending.Remove(node);
                    if (record.Kind == MetricsStorageRecordKind.Checkpoint) this.checkpoints.Remove(record.Id);
                }

                node = next;
            }

            while (this.pending.Count == 0 && result.Count < options.BatchSize && this.summaries.First is { } summary &&
                this.activeBytes + summary.Value.Record.AccountedBytes <= options.BatchBytes)
            {
                result.Add(summary.Value.Record);
                this.activeBytes += summary.Value.Record.AccountedBytes;
                this.activeAdmissions.Add(summary.Value.Admission);
                this.summaries.RemoveFirst();
            }

            this.active = result.Count == 0 ? null : Array.AsReadOnly(result.ToArray());
            return this.active ?? [];
        }
    }

    /// <summary>Releases only a successfully settled active batch.</summary>
    /// <example><code>queue.CompleteBatch();</code></example>
    public void CompleteBatch()
    {
        lock (this.gate)
        {
            foreach (var admission in this.activeAdmissions) this.admissions.Remove(admission);
            this.activeAdmissions.Clear();
            this.bytes -= this.activeBytes;
            this.activeBytes = 0;
            this.active = null;
        }
    }

    /// <summary>Discards all pre-clear or abandoned ownership.</summary>
    /// <example><code>queue.Clear();</code></example>
    public void Clear()
    {
        lock (this.gate)
        {
            this.pending.Clear();
            this.summaries.Clear();
            this.summaryLosses = 0;
            this.checkpoints.Clear();
            this.admissions.Clear();
            this.activeAdmissions.Clear();
            this.active = null;
            this.activeBytes = 0;
            this.bytes = 0;
            this.dropped = 0;
            this.expired = 0;
            this.rejected = 0;
        }
    }

    /// <summary>Assigns the initial durable generation once after the source has restored.</summary>
    /// <example><code>queue.BindBootstrap(generation, readySources);</code></example>
    public void BindBootstrap(long generation, IReadOnlySet<string> readySources)
    {
        lock (this.gate)
        {
            for (var node = this.pending.First; node is not null; node = node.Next)
            {
                var record = node.Value.Record;
                if (record.Generation == 0 && readySources.Contains(record.SourceKey))
                    node.Value = node.Value with { Record = record with { Generation = generation } };
            }
        }
    }

    /// <summary>Reports observations whose original expiration passed before persistence.</summary>
    /// <example><code>queue.ReportExpired(count);</code></example>
    public void ReportExpired(int count = 1) { lock (this.gate) { this.expired += count; this.dropped += count; } }

    /// <summary>Reports bounded observations rejected by lost resource ownership or invalid admission.</summary>
    /// <example><code>queue.ReportRejected(result.Rejected);</code></example>
    public void ReportRejected(int count = 1) { lock (this.gate) { this.rejected += count; this.dropped += count; } }

    private void RemovePending(LinkedListNode<Entry> node)
    {
        var record = node.Value.Record;
        this.pending.Remove(node);
        this.bytes -= record.AccountedBytes;
        if (record.Kind == MetricsStorageRecordKind.Checkpoint) this.checkpoints.Remove(record.Id);
    }

    private readonly record struct Entry(MetricsStorageRecord Record, LinkedListNode<DateTimeOffset> Admission);
}
