// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Text;
using System.Text.Json;

/// <summary>Builds bounded UTC summaries on the serialized storage writer after raw persistence succeeds.</summary>
/// <example><code>accumulator.Accumulate(record, fields); var summaries = accumulator.CloseBefore(watermark);</code></example>
public sealed class MetricsHistoryAccumulator
{
    private const int MaximumBytes = 16 * 1024 * 1024;
    private static readonly int[] Widths = [60, 900];
    private readonly Dictionary<(string Stream, int Width, long At, long Epoch, long Fence, Guid Run, long Generation), Bucket> buckets = [];
    private int bytes;
    private long watermark = long.MinValue;

    /// <summary>Gets the number of derived observations omitted since the last reset.</summary>
    /// <example><code>var losses = accumulator.Omitted;</code></example>
    public long Omitted { get; private set; }

    /// <summary>Accumulates an acknowledged observation. Each width is calculated directly from raw samples.</summary>
    /// <example><code>accumulator.Accumulate(row, MetricsHistoryField.Chart(row));</code></example>
    public void Accumulate(MetricsStorageRecord row, IReadOnlyList<MetricsHistoryField> fields)
    {
        if (row.Kind != MetricsStorageRecordKind.History || row.Generation < 1 || row.SourceKey == MetricsHistorySummary.Source) return;
        if (fields.Count is 0 or > 64 || fields.Any(f => f.Name is not { Length: > 0 and <= 128 } || f.Cadence <= 0 ||
            f.Value.HasValue && !double.IsFinite(f.Value.Value) || f.Unit?.Length > 64 || f.State?.Length > 32))
        {
            this.Omitted++;
            return;
        }

        foreach (var seconds in Widths)
        {
            var width = seconds * 1000L;
            var at = row.ObservedAt - (row.ObservedAt % width + width) % width;
            if (at + width <= this.watermark) { this.Omitted++; continue; }

            var key = (row.StreamKey, seconds, at, row.CollectionVersion, row.ResourceLeaseFence, row.CollectedByRunId, row.Generation);
            if (!this.buckets.TryGetValue(key, out var bucket))
            {
                var charge = checked(2048 + row.AccountedBytes - row.PayloadBytes);
                if (this.buckets.Count >= 2048 || charge > MaximumBytes - this.bytes) { this.Omitted++; continue; }

                bucket = new Bucket(row with { PayloadJson = "", PayloadBytes = 0 }, (int)charge);
                this.buckets.Add(key, bucket);
                this.bytes += bucket.Charge;
            }

            if (bucket.Template.OwnerKey != row.OwnerKey || bucket.Template.SourceKey != row.SourceKey ||
                bucket.Template.ResourceId != row.ResourceId || bucket.Template.WriterRunId != row.WriterRunId)
            {
                bucket.Partial = true;
                this.Omitted++;
                continue;
            }

            bucket.Expires = Math.Min(bucket.Expires, row.ExpiresAt);
            foreach (var field in fields)
            {
                if (field.At < at || field.At >= at + width || !bucket.Add(field, ref this.bytes))
                {
                    bucket.Partial = true;
                    this.Omitted++;
                }
            }
        }
    }

    /// <summary>Seals completed buckets only after earlier raw work drains. Late records stay available at raw resolution.</summary>
    /// <example><code>var sealedRows = accumulator.CloseBefore(now.ToUnixTimeMilliseconds());</code></example>
    public IEnumerable<MetricsStorageRecord> CloseBefore(long utcMilliseconds, Func<MetricsStorageRecord, bool> ownsResource = null)
    {
        this.watermark = Math.Max(this.watermark, utcMilliseconds);
        foreach (var key in this.buckets.Keys.ToArray())
        {
            var bucket = this.buckets[key];
            var lost = bucket.Template.OwnershipKind == MetricsOwnershipKind.SharedResource && ownsResource?.Invoke(bucket.Template) == false;
            if (!lost && key.At + key.Width * 1000L > utcMilliseconds) continue;
            this.buckets.Remove(key);
            this.bytes -= bucket.Charge;
            if (lost) { this.Omitted++; continue; }

            if (bucket.Expires <= utcMilliseconds || bucket.Fields.Count == 0) continue;

            var segments = bucket.Fields.Values.SelectMany(list => list.Select(extrema => extrema.Export())).ToArray();
            var payload = JsonSerializer.Serialize(new MetricsHistorySummary(key.Width, segments, bucket.Partial));
            var stream = MetricsStorageIdentity.SummaryStreamKey(key.Stream, key.Width);
            yield return bucket.Template with
            {
                SourceKey = MetricsHistorySummary.Source,
                PayloadVersion = 1,
                Id = MetricsStorageIdentity.SummaryId(bucket.Template, stream, key.At),
                StreamKey = stream,
                CollectionRequestId = null,
                ObservedAt = key.At,
                ExpiresAt = bucket.Expires,
                PayloadJson = payload,
                PayloadBytes = Encoding.UTF8.GetByteCount(payload)
            };
        }
    }

    /// <summary>Discards all unfinished history at a generation boundary.</summary>
    /// <example><code>accumulator.Reset();</code></example>
    public void Reset()
    {
        this.buckets.Clear();
        this.bytes = 0;
        this.watermark = long.MinValue;
        this.Omitted = 0;
    }

    private sealed class Bucket(MetricsStorageRecord template, int charge)
    {
        public readonly MetricsStorageRecord Template = template;
        public readonly Dictionary<string, List<Extrema>> Fields = new(StringComparer.Ordinal);
        public long Expires = template.ExpiresAt;
        public int Charge = charge;
        public bool Partial;

        public bool Add(MetricsHistoryField field, ref int total)
        {
            this.Fields.TryGetValue(field.Name, out var segments);
            if (segments is { Count: > 0 })
            {
                var last = segments[^1].Last;
                if (last.At > field.At) return false;
                if (last.At == field.At) return last == field;
                if (last.Value.HasValue == field.Value.HasValue && last.Capacity == field.Capacity &&
                    last.Cadence == field.Cadence && field.At - last.At <= field.Cadence * 1.5)
                {
                    segments[^1].Add(field);
                    return true;
                }

                if (segments.Count >= 4)
                {
                    segments[^1].Add(field);
                    return false;
                }
            }

            // Includes up to four retained points, bounded field metadata and index/list overhead.
            const int segmentCharge = 4096;
            if (total + segmentCharge > MaximumBytes || segments is null && this.Fields.Count >= 64) return false;
            total += segmentCharge;
            this.Charge += segmentCharge;
            if (segments == null) this.Fields[field.Name] = segments = [];
            segments.Add(new Extrema(field));
            return true;
        }
    }

    private sealed class Extrema(MetricsHistoryField first)
    {
        private readonly MetricsHistoryField initial = first;
        private MetricsHistoryField min = first;
        private MetricsHistoryField max = first;
        private int count = 1;
        public MetricsHistoryField Last = first;

        public void Add(MetricsHistoryField value)
        {
            this.count++;
            this.Last = value;
            if (!value.Value.HasValue) return;
            if (!this.min.Value.HasValue || MetricsHistoryField.ValueComparer.Compare(value, this.min) < 0) this.min = value;
            if (!this.max.Value.HasValue || MetricsHistoryField.ValueComparer.Compare(value, this.max) > 0) this.max = value;
        }

        public MetricsHistorySegment Export() => new(this.count, new[] { this.initial, this.min, this.max, this.Last }.DistinctBy(p => p.At).OrderBy(p => p.At).ToArray());
    }
}
