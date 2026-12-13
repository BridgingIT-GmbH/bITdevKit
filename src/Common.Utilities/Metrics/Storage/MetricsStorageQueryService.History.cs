// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Text.Json;

/// <summary>Reads exact raw and summary streams under one shared provider budget.</summary>
/// <example><code>var result = await queries.ReadAsync(query with { Window = window });</code></example>
public sealed partial class MetricsStorageQueryService
{
    private async Task<WindowRead> ReadWindowAsync(MetricsHistoryWindow window, MetricsStorageRecord[] streams, long generation,
        long cutoff, int pages, long bytes, long examined, List<MetricsStorageRecord> history, CancellationToken token)
    {
        var slices = MetricsHistoryPlan.Create(window);
        var pending = new Queue<StreamRead>(streams.Take(this.policies.QueryMaxSeries).Select(s => new StreamRead(s, slices, this.policies.HistoryPoints)));
        var summaries = new List<MetricsHistoryBucket>();
        var reasons = new HashSet<string>();
        if (streams.Length > this.policies.QueryMaxSeries) reasons.Add("budget");
        if (window.From < cutoff - this.policies.Retention.TotalMilliseconds) reasons.Add("retention");

        while (pending.TryDequeue(out var stream))
        {
            if (pages >= this.policies.QueryMaxPages || bytes >= this.policies.QueryCacheBytes)
            {
                reasons.Add("budget");
                break;
            }

            if (!control.IsStorageEnabled) throw new OperationCanceledException(token);
            var slice = stream.Slices.Peek();
            var raw = slice.Seconds == 1;
            var key = raw ? stream.Header.StreamKey : MetricsStorageIdentity.SummaryStreamKey(stream.Header.StreamKey, slice.Seconds);
            var query = new MetricsHistoryQuery(generation, key, cutoff, Math.Min(stream.Remaining, this.policies.ReadPageSize),
                stream.Cursor, slice.From, slice.To - 1) { RemainingBytes = this.policies.QueryCacheBytes - bytes };
            var page = await provider.ReadHistoryAsync(query, token).ConfigureAwait(false);
            pages++;
            if (!page.IsSuccess) throw new InvalidOperationException("History read failed.");
            if (page.Value.CapacityLimited) reasons.Add("budget");
            var rows = page.Value.Records;
            examined += page.Value.Examined;
            var pageBytes = rows.Sum(r => r.AccountedBytes);
            if (pageBytes > query.RemainingBytes) { reasons.Add("budget"); break; }

            bytes += pageBytes;

            foreach (var row in rows)
            {
                if (row.Generation != generation || row.OwnerKey != stream.Header.OwnerKey || row.StreamKey != key ||
                    row.ObservedAt < slice.From || row.ObservedAt >= slice.To || row.Kind != MetricsStorageRecordKind.History ||
                    row.SourceKey != (raw ? stream.Header.SourceKey : MetricsHistorySummary.Source))
                {
                    reasons.Add("invalid-data");
                    continue;
                }

                if (raw)
                {
                    history.Add(row);
                    continue;
                }

                if (!TryReadSummary(row, slice.Seconds, out var summary))
                {
                    reasons.Add("invalid-data");
                    continue;
                }

                if (summary.Partial) reasons.Add("gap");
                stream.Found.Add(row.ObservedAt);
                summaries.Add(new(stream.Header.StreamKey, row, summary));
            }

            stream.Remaining -= rows.Count;
            if (page.Value.BudgetLimited)
            {
                reasons.Add("budget");
                continue;
            }

            if (page.Value.HasMore)
            {
                if (string.IsNullOrEmpty(page.Value.Cursor) || !stream.Cursors.Add(page.Value.Cursor) || page.Value.Examined == 0)
                {
                    reasons.Add("invalid-data");
                    continue;
                }

                stream.Cursor = page.Value.Cursor;
            }
            else
            {
                stream.Slices.Dequeue();
                stream.Cursor = null;
                stream.Cursors.Clear();
                if (!raw) stream.AddFallback(slice, reasons);
                stream.Found.Clear();
            }

            if (stream.Slices.Count == 0) continue;
            if (stream.Remaining > 0) pending.Enqueue(stream);
            else reasons.Add("budget");
        }

        var returned = history.Select(r => r.StreamKey).Concat(summaries.Select(s => s.Stream)).Distinct().Count();
        var last = history.Select(r => (long?)r.ObservedAt).Concat(summaries.SelectMany(b => b.Summary.Segments)
            .SelectMany(s => s.Points).Select(f => (long?)f.At)).Max();
        var coverage = new MetricsHistoryCoverage(reasons.Count != 0 ? "partial" : returned > 0 ? "complete" : "empty",
            reasons.Count == 0 && returned == 0 ? ["no-samples"] : reasons.Order(StringComparer.Ordinal).ToArray(),
            false, last.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(last.Value) : null, streams.Length, returned,
            DateTimeOffset.FromUnixTimeMilliseconds(window.From), DateTimeOffset.FromUnixTimeMilliseconds(window.To), window.ResolutionSeconds);
        return new(pages, bytes, examined, coverage, summaries);
    }

    private static bool TryReadSummary(MetricsStorageRecord row, int seconds, out MetricsHistorySummary summary)
    {
        summary = null;
        if (row.PayloadVersion != 1 || row.ObservedAt % (seconds * 1000L) != 0 ||
            row.Id != MetricsStorageIdentity.SummaryId(row, row.StreamKey, row.ObservedAt)) return false;
        try
        {
            summary = JsonSerializer.Deserialize<MetricsHistorySummary>(row.PayloadJson);
            return summary?.Seconds == seconds && summary.Segments is { Length: > 0 and <= 256 } &&
                summary.Segments.All(s => s is { Count: > 0, Points.Length: > 0 and <= 4 } &&
                    s.Count >= s.Points.Length && s.Points.All(p => p is { Name.Length: > 0 and <= 128, Cadence: > 0 } &&
                        p.Name == s.Points[0].Name && (p.Value == null || double.IsFinite(p.Value.Value)) &&
                        p.At >= row.ObservedAt && p.At < row.ObservedAt + seconds * 1000L) &&
                    s.Points.Zip(s.Points.Skip(1), (left, right) => left.At < right.At).All(valid => valid));
        }
        catch (JsonException) { return false; }
    }

    private sealed record WindowRead(int Pages, long Bytes, long Examined, MetricsHistoryCoverage Coverage, List<MetricsHistoryBucket> Summaries);

    private sealed class StreamRead(MetricsStorageRecord header, IReadOnlyList<MetricsHistorySlice> slices, int remaining)
    {
        public readonly MetricsStorageRecord Header = header;
        public readonly Queue<MetricsHistorySlice> Slices = new(slices);
        public readonly HashSet<long> Found = [];
        public readonly HashSet<string> Cursors = [];
        public string Cursor;
        public int Remaining = remaining;
        private int fallbacks;

        public void AddFallback(MetricsHistorySlice slice, HashSet<string> reasons)
        {
            var step = slice.Seconds * 1000L;
            var end = Math.Min(slice.To, this.Header.ObservedAt + 1);
            for (var at = slice.From; at < end;)
            {
                if (this.Found.Contains(at)) { at += step; continue; }

                var start = at;
                do { at += step; }
                while (at < end && !this.Found.Contains(at));

                if (this.fallbacks >= 2)
                {
                    reasons.Add("missing-summary");
                    break;
                }

                this.Slices.Enqueue(new(start, at, slice.Seconds == 900 ? 60 : 1));
                this.fallbacks++;
            }
        }
    }
}
