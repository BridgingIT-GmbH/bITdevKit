// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Tests.Metrics;

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using Shouldly;
using Xunit;

/// <summary>Runs a full metrics storage proof only for the explicitly selected target.</summary>
/// <param name="target">The memory, sqlserver, postgres, sqlite, or litedb target.</param>
/// <example><code>[MetricsStorageScaleFact("memory")]</code></example>
public sealed class MetricsStorageScaleFactAttribute(string target) : FactAttribute
{
    /// <inheritdoc />
    public override string Skip { get; set; } = Environment.GetEnvironmentVariable("BDK_METRICS_STORAGE_PROOF") == "1" && Environment.GetEnvironmentVariable("BDK_METRICS_STORAGE_TARGET") == target
        ? null : "Set BDK_METRICS_STORAGE_PROOF=1 and select this BDK_METRICS_STORAGE_TARGET.";
}

/// <summary>Prevents other test collections from affecting qualification timings and memory.</summary>
/// <example><code>[Collection("MetricsStorageScale")]</code></example>
[CollectionDefinition("MetricsStorageScale", DisableParallelization = true)]
public sealed class MetricsStorageScaleCollection;

/// <summary>Streams deterministic real records and verifies bounded operations at increasing scale.</summary>
/// <example><code>await MetricsStorageScaleFixture.RunAsync(store, clock, "memory", probe);</code></example>
public static class MetricsStorageScaleFixture
{
    private const int Streams = 1000;
    private const int Runs = 200;
    private const int SharedResources = 10;
    private const int Seed = 417029;
    private static readonly Dictionary<Guid, (string Owner, string Node)> OwnerKeys = [];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Checks an exact spike at weekly and raw resolution with optional unrelated disk traffic.</summary>
    /// <example><code>await MetricsStorageScaleFixture.SeedInvestigationAsync(store, clock, "memory");</code></example>
    public static async Task SeedInvestigationAsync(IMetricsStorageProvider provider, MetricsTestTimeProvider clock, string target,
        Func<IReadOnlyList<MetricsStorageRecord>, CancellationToken, Task> seed = null,
        Func<bool, CancellationToken, Task> fixtureIndexes = null)
    {
        clock.Advance(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero) - clock.GetUtcNow());
        var node = new NodeIdentityProvider().GetCurrent() with { NodeId = "worker_a", ProcessStartedUtc = clock.GetUtcNow().AddDays(-7) };
        var state = (await provider.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var end = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var peak = new DateTimeOffset(2026, 12, 6, 9, 30, 45, 123, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var stream = MetricsStorageIdentity.Hash("week", target);
        var header = Row(state, clock, stream, 1, 256) with
        {
            Kind = MetricsStorageRecordKind.Checkpoint, Id = MetricsStorageIdentity.CheckpointId(state.Generation, stream)
        };
        var rows = new List<MetricsStorageRecord> { header };
        var accumulator = new MetricsHistoryAccumulator();
        for (var index = 0; index < 604800; index++)
        {
            var at = end - 604800000 + index * 1000L + 123;
            var raw = header with { ObservedAt = at, ExpiresAt = at + 604800000, Kind = MetricsStorageRecordKind.History };
            var value = at == peak ? 99 : 1;
            accumulator.Accumulate(raw, [new("cpu", at, value, 1000)]);
            if (index % 60 == 59) rows.AddRange(accumulator.CloseBefore(at + 877));
            if (at >= peak - 150000 && at < peak + 150000)
            {
                var payload = value.ToString(CultureInfo.InvariantCulture);
                rows.Add(raw with { Id = MetricsStorageIdentity.Hash("raw", payload, at.ToString(CultureInfo.InvariantCulture)), PayloadJson = payload, PayloadBytes = payload.Length });
            }
        }

        accumulator.Omitted.ShouldBe(0);
        rows.Count.ShouldBe(1 + 10080 + 672 + 300);
        await WriteAsync(provider, state, rows, CancellationToken.None);
        // Keep the discontinuous samples and shared data off the complete reference stream.
        var other = node with { RunId = Guid.NewGuid() };
        var writer = (await provider.OpenAsync(new(other.RunId, other, Guid.NewGuid()))).Value;
        var resource = MetricsStorageIdentity.Hash("incident_shared", target);
        var protocol = new MetricsStorageProtocol(provider, new MetricsStorageOptions());
        var lease = await protocol.LeaseAsync(new(other, writer.Generation, writer.Token, resource, "metrics",
            TimeSpan.FromSeconds(30), MetricsResourceLeaseAction.Acquire, Guid.NewGuid()), CancellationToken.None);
        lease.IsSuccess.ShouldBeTrue();
        lease.Value.Owned.ShouldBeTrue();
        var owner = MetricsOwner.ForResource(resource);
        var extra = new List<MetricsStorageRecord>();
        foreach (var shared in new[] { false, true })
        {
            var key = MetricsStorageIdentity.Hash(shared ? "shared" : "interrupted", target);
            var point = Row(writer, clock, key, 1, 256) with
            {
                Id = MetricsStorageIdentity.CheckpointId(writer.Generation, key), Kind = MetricsStorageRecordKind.Checkpoint,
                SourceKey = "incident_probe", PayloadJson = "1", PayloadBytes = 1
            };
            if (shared) point = point with
            {
                OwnershipKind = MetricsOwnershipKind.SharedResource, OwnerKey = owner.Key, NodeId = "", NodeKey = "",
                RunId = Guid.Empty, ResourceId = resource, ResourceLeaseToken = lease.Value.Lease.Token, ResourceLeaseFence = lease.Value.Lease.Fence
            };
            extra.Add(point);
            foreach (var seconds in new[] { 10, 1 })
            {
                extra.Add(point with { Id = MetricsStorageIdentity.Hash(key, seconds.ToString(CultureInfo.InvariantCulture)),
                    Kind = MetricsStorageRecordKind.History, ObservedAt = end - seconds * 1000 });
            }
        }

        await WriteAsync(provider, writer, extra, CancellationToken.None);
        var before = await ReadIncidentWeekAsync();
        var unrelated = seed == null ? 0 : Environment.GetEnvironmentVariable("BDK_METRICS_STORAGE_SMOKE") == "1" ? 100000 : 5000000;
        if (seed != null)
        {
            await fixtureIndexes(false, CancellationToken.None);
            try
            {
                var keys = Enumerable.Range(0, Streams).Select(i => MetricsStorageIdentity.Hash("other", i.ToString(CultureInfo.InvariantCulture))).ToArray();
                for (var offset = 0; offset < unrelated; offset += 512)
                {
                    var batch = Enumerable.Range(offset, Math.Min(unrelated - offset, 512)).Select(i =>
                        Row(state, clock, keys[i % Streams], i + 2, 256) with { Id = i.ToString("x16", CultureInfo.InvariantCulture) + stream[16..] }).ToArray();
                    await seed(batch, CancellationToken.None);
                }
            }
            finally { await fixtureIndexes(true, CancellationToken.None); }
        }

        var after = await ReadIncidentWeekAsync();
        after.ShouldBe(before);
        var folder = Environment.GetEnvironmentVariable("BDK_METRICS_INVESTIGATION_RESULTS") ?? Path.Combine(AppContext.BaseDirectory, "metrics-investigation");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, $"scale-{target}.json"), JsonSerializer.Serialize(new
        {
            target, unrelated, peak, before = JsonSerializer.Deserialize<JsonElement>(before),
            after = JsonSerializer.Deserialize<JsonElement>(after), generated = 604800, summaries = 10752, zoomRaw = 300
        }, JsonOptions));

        async Task<string> ReadIncidentWeekAsync()
        {
            var options = new MetricsStorageOptions();
            var reader = new MetricsStorageQueryService(provider, options, new MetricsControl(new(), options), clock);
            var results = new List<object>();
            foreach (var window in new[] { new MetricsHistoryWindow(end - 604800000, end), new MetricsHistoryWindow(peak - 150000, peak + 150000) })
            {
                var request = new MetricsStorageReadQuery(new(node.NodeId, node.RunId), ["qualification"], ["qualification"]) { Window = window };
                var response = await reader.ReadAsync(request);
                response.IsSuccess.ShouldBeTrue();
                var result = response.Value;
                result.Coverage.Coverage.ShouldBe("complete");
                result.Summaries.Count.ShouldBe(window.ResolutionSeconds == 900 ? 672 : 0);
                result.History.Count.ShouldBe(window.ResolutionSeconds == 1 ? 300 : 0);
                var series = MetricsHistorySeries.MergeSlices(result,
                    row => [new("cpu", row.ObservedAt, double.Parse(row.PayloadJson, CultureInfo.InvariantCulture), 1000)], out var partial).Single();
                partial.ShouldBeFalse();
                series.Points.Single(p => p.Value == 99).At.ShouldBe(peak);
                result.Pages.ShouldBeLessThanOrEqualTo(64);
                result.Bytes.ShouldBeLessThanOrEqualTo(16 * 1024 * 1024);
                results.Add(new { window.ResolutionSeconds, result.Pages, result.Examined, result.Bytes, points = series.Points.Count });
            }

            var probes = new MetricsStorageReadQuery(new(node.NodeId), ["incident_probe"], ["incident_probe"]) { Window = new(end - 300000, end) };
            var read = (await reader.ReadAsync(probes)).Value;
            var merged = MetricsHistorySeries.MergeSlices(read, row => [new("probe", row.ObservedAt, 1, 1000)], out var hasBreak);
            hasBreak.ShouldBeTrue();
            merged.Count.ShouldBe(2);
            merged.All(series => series.Points.Count == 3 && series.Points[1].Value == null).ShouldBeTrue();
            var isolated = (await reader.ReadAsync(probes with { Selection = new(node.NodeId, node.RunId) })).Value;
            isolated.Checkpoints.Single().ResourceId.ShouldBe(resource);
            isolated.History.Count.ShouldBe(2);
            results.Add(new { interrupted = true, shared = 1, read.Pages, read.Examined, read.Bytes });
            return JsonSerializer.Serialize(results);
        }
    }

    /// <summary>Runs the standard or wide-payload qualification without building an unbounded fixture list.</summary>
    /// <param name="provider">The actual storage target.</param>
    /// <param name="clock">The shared deterministic observation clock.</param>
    /// <param name="target">The selected target name.</param>
    /// <param name="accessProbe">Native index-plan and fixture-count inspection.</param>
    /// <param name="wide">Whether to run the separate 100,000-record wide profile.</param>
    /// <param name="cancellationToken">The qualification cancellation token.</param>
    /// <param name="seed">Optional bounded native fixture inserts.</param>
    /// <param name="fixtureIndexes">Rebuilds fixture indexes before every production operation probe.</param>
    /// <example><code>await MetricsStorageScaleFixture.RunAsync(store, clock, target, InspectAsync);</code></example>
    public static async Task RunAsync(IMetricsStorageProvider provider, MetricsTestTimeProvider clock, string target,
        Func<MetricsStorageState, string, CancellationToken, Task<object>> accessProbe, bool wide = false, CancellationToken cancellationToken = default,
        Func<IReadOnlyList<MetricsStorageRecord>, CancellationToken, Task> seed = null,
        Func<bool, CancellationToken, Task> fixtureIndexes = null)
    {
        var smoke = Environment.GetEnvironmentVariable("BDK_METRICS_STORAGE_SMOKE") == "1";
        var payloadBytes = wide ? 16384 : 256;
        var scales = wide || smoke ? new[] { 100000 } : new[] { 100000, 1000000, 5000000 };

        var source = new
        {
            Commit = RunGit("rev-parse HEAD"),
            Dirty = RunGit("status --porcelain"),
            Runtime = RuntimeInformation.FrameworkDescription,
            OperatingSystem = RuntimeInformation.OSDescription,
            Processors = Environment.ProcessorCount,
            MachineMemory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            AssemblyVersion = typeof(IMetricsStorageProvider).Assembly.GetName().Version?.ToString()
        };

        var evidence = new Dictionary<string, object>
        {
            ["target"] = target, ["seed"] = Seed, ["profile"] = wide ? "wide" : "standard",
            ["smoke"] = smoke, ["payloadBytes"] = payloadBytes, ["source"] = source,
            ["startedAtUtc"] = DateTimeOffset.UtcNow, ["qualified"] = false, ["seeding"] = seed is null ? "provider-batches" : "native-bounded-fixture",
            ["secondaryIndexes"] = fixtureIndexes is null ? "maintained-during-fixture" : "rebuilt-before-each-production-probe",
            ["fixtureIdentities"] = seed is null ? "hashed" : "ordered-prefix-with-hashed-suffix"
        };

        var results = new List<object>(); evidence["scales"] = results;
        var began = Stopwatch.GetTimestamp();
        try
        {
            var nodes = Enumerable.Range(0, Runs).Select(index => new NodeIdentityProvider().GetCurrent() with
            {
                NodeId = "qualification_" + (index / 2).ToString("D3", CultureInfo.InvariantCulture),
                RunId = Guid.ParseExact(MetricsStorageIdentity.Hash("qualification-run", index.ToString(CultureInfo.InvariantCulture))[..32], "N"),
                ProcessStartedUtc = clock.GetUtcNow().AddMinutes(-index)
            }).ToArray();
            var opened = await provider.OpenAsync(new(nodes[0].RunId, nodes[0], Guid.NewGuid()), cancellationToken); opened.IsSuccess.ShouldBeTrue();
            var state = opened.Value;
            var streamKeys = Enumerable.Range(0, Streams).Select(index => MetricsStorageIdentity.Hash("qualification", index.ToString(CultureInfo.InvariantCulture))).ToArray();
            var sequence = 0;
            var retired = Enumerable.Range(1, 1000).Select(index => Row(state, clock, streamKeys[index % Streams], ++sequence, payloadBytes)).ToArray();
            await WriteAsync(provider, state, retired, cancellationToken);
            state = (await provider.ClearAsync(new(state.WriterRunId, state.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), state.Token), cancellationToken)).Value;
            var writers = new MetricsStorageState[Runs]; writers[0] = state;
            for (var index = 1; index < Runs; index++) writers[index] = (await provider.OpenAsync(new(nodes[index].RunId, nodes[index], Guid.NewGuid()), cancellationToken)).Value;
            var writerLookup = writers.ToDictionary(writer => writer.WriterRunId);
            evidence["logicalNodes"] = Runs / 2; evidence["runsPerNode"] = 2; evidence["sharedResources"] = SharedResources;
            clock.Advance(TimeSpan.FromDays(-8));
            var expired = Enumerable.Range(1, 1000).Select(index => Row(state, clock, MetricsStorageIdentity.Hash("expired", index.ToString(CultureInfo.InvariantCulture)), ++sequence, payloadBytes)).ToArray();
            await WriteAsync(provider, state, expired, cancellationToken);
            clock.Advance(TimeSpan.FromDays(8));
            var checkpoints = streamKeys.Select((stream, index) =>
            {
                var row = Row(writers[index / (Streams / Runs)], clock, stream, ++sequence, payloadBytes);
                return row with { Kind = MetricsStorageRecordKind.Checkpoint, Id = MetricsStorageIdentity.CheckpointId(state.Generation, stream) };
            }).ToArray();
            await WriteAsync(provider, state, checkpoints, cancellationToken, writers: writerLookup);
            var protocol = new MetricsStorageProtocol(provider, new MetricsStorageOptions());
            for (var index = 0; index < SharedResources; index++)
            {
                var resource = MetricsStorageIdentity.Hash("shared-qualification", index.ToString(CultureInfo.InvariantCulture));
                var resourceWriter = await RenewAsync(provider, writers[2], cancellationToken); writerLookup[resourceWriter.WriterRunId] = resourceWriter;
                var lease = await protocol.LeaseAsync(new(nodes[2], resourceWriter.Generation, resourceWriter.Token, resource, "metrics", TimeSpan.FromSeconds(30), MetricsResourceLeaseAction.Acquire, Guid.NewGuid()), cancellationToken);
                lease.IsSuccess.ShouldBeTrue(); lease.Value.Owned.ShouldBeTrue();
                var owner = MetricsOwner.ForResource(resource); var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("shared-checkpoint", resource), owner);
                var point = Row(resourceWriter, clock, stream, ++sequence, payloadBytes) with
                {
                    Kind = MetricsStorageRecordKind.Checkpoint, Id = MetricsStorageIdentity.CheckpointId(state.Generation, stream), OwnershipKind = MetricsOwnershipKind.SharedResource,
                    OwnerKey = owner.Key, NodeId = "", NodeKey = "", RunId = Guid.Empty, ResourceId = resource, ResourceLeaseToken = lease.Value.Lease.Token, ResourceLeaseFence = lease.Value.Lease.Fence
                };

                (await provider.WriteBatchAsync(new(resourceWriter.WriterRunId, state.Generation, [point], resourceWriter.Token), cancellationToken)).Value.Accepted.ShouldBe(1);
            }

            var seeded = 0;
            foreach (var scale in scales)
            {
                if (fixtureIndexes is not null) await fixtureIndexes(false, cancellationToken);
                var batch = new List<MetricsStorageRecord>(512);
                var nextProgress = seeded + 100000;
                while (seeded < scale)
                {
                    var index = seeded++;
                    var streamIndex = StreamFor(index);
                    var row = Row(writers[streamIndex / (Streams / Runs)], clock, streamKeys[streamIndex], ++sequence, payloadBytes);
                    // Fixture construction uses ordered unique keys; the production write probes retain hashed IDs.
                    if (seed is not null) row = row with { Id = index.ToString("x16", CultureInfo.InvariantCulture) + row.Id[16..] };

                    batch.Add(row);
                    if (batch.Count == 512 || seeded == scale)
                    {
                        await WriteAsync(provider, state, batch, cancellationToken, seed, writerLookup);
                        batch.Clear();
                        if (seeded >= nextProgress || seeded == scale)
                        {
                            Console.WriteLine($"Metrics {target} {(wide ? "wide" : "standard")}: seeded {seeded:N0} actual records in {Stopwatch.GetElapsedTime(began).TotalSeconds:F1}s.");
                            nextProgress = seeded + 100000;
                        }
                    }
                }

                if (fixtureIndexes is not null) await fixtureIndexes(true, cancellationToken);
                var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
                var probeAt = Stopwatch.GetTimestamp();
                var page = await provider.ReadHistoryAsync(new(state.Generation, streamKeys[0], now), cancellationToken);
                page.IsSuccess.ShouldBeTrue(); page.Value.Examined.ShouldBeLessThanOrEqualTo(256);
                page.Value.Records.Count.ShouldBe(Math.Min(256, FirstStreamRecords(scale)));
                page.Value.Records.Sum(record => record.AccountedBytes).ShouldBeLessThanOrEqualTo(4194304L);
                var missing = await provider.ReadHistoryAsync(new(state.Generation, MetricsStorageIdentity.Hash("missing"), now), cancellationToken);
                missing.IsSuccess.ShouldBeTrue(); missing.Value.Records.ShouldBeEmpty(); missing.Value.Examined.ShouldBe(0);
                var latest = new List<MetricsStorageRecord>(); string cursor = null;
                do
                {
                    var next = await provider.ReadHistoryAsync(new(state.Generation, streamKeys[0], now, Math.Min(256, 900 - latest.Count), cursor), cancellationToken);
                    next.IsSuccess.ShouldBeTrue(); next.Value.Examined.ShouldBeLessThanOrEqualTo(256);
                    latest.AddRange(next.Value.Records); cursor = next.Value.HasMore ? next.Value.Cursor : null;
                } while (cursor is not null && latest.Count < 900);
                latest.Count.ShouldBe(Math.Min(900, FirstStreamRecords(scale)));
                latest.Select(record => record.Id).Distinct().Count().ShouldBe(latest.Count);
                latest.Select(record => record.ObservedAt).ShouldBe(latest.Select(record => record.ObservedAt).OrderDescending());
                var checkpointCount = 0; cursor = null;
                do
                {
                    var next = await provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, 256, cursor), cancellationToken);
                    next.IsSuccess.ShouldBeTrue(); checkpointCount += next.Value.Records.Count; cursor = next.Value.HasMore ? next.Value.Cursor : null;
                } while (cursor is not null);
                checkpointCount.ShouldBe(Streams + SharedResources);
                var nodePage = await provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, OwnershipKind: MetricsOwnershipKind.NodeRun, NodeId: nodes[0].NodeId), cancellationToken);
                nodePage.IsSuccess.ShouldBeTrue(); nodePage.Value.Records.Count.ShouldBe(10); nodePage.Value.Examined.ShouldBeLessThanOrEqualTo(256);
                var runPage = await provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, OwnershipKind: MetricsOwnershipKind.NodeRun, NodeId: nodes[0].NodeId, RunId: nodes[0].RunId), cancellationToken);
                runPage.IsSuccess.ShouldBeTrue(); runPage.Value.Records.Count.ShouldBe(5);
                var shared = await provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, OwnershipKind: MetricsOwnershipKind.SharedResource), cancellationToken);
                shared.IsSuccess.ShouldBeTrue(); shared.Value.Records.Count.ShouldBe(SharedResources);
                shared.Value.Records.Select(record => record.ResourceId).Distinct().Count().ShouldBe(SharedResources);
                var views = new MetricsStorageQueryService(provider, new(), new MetricsControl(new(), new()), clock);
                var selected = await views.ReadAsync(new(new(nodes[0].NodeId), ["qualification"]), cancellationToken);
                selected.IsSuccess.ShouldBeTrue(); selected.Value.Checkpoints.Count.ShouldBe(10 + SharedResources);
                var exact = await views.ReadAsync(new(new(nodes[0].NodeId, nodes[0].RunId), ["qualification"]), cancellationToken);
                exact.Value.Checkpoints.Count.ShouldBe(5 + SharedResources);
                var all = await views.ReadAsync(new(new(AllNodes: true), ["qualification"]), cancellationToken);
                all.IsSuccess.ShouldBeTrue();
                var allRecords = all.Value.Checkpoints.ToList();
                var allPages = 1;
                while (!all.Value.Complete)
                {
                    all.Value.CheckpointsAfter.Count.ShouldBeGreaterThan(0);
                    all.Value.Bytes.ShouldBeLessThanOrEqualTo(16777216L);
                    all = await views.ReadAsync(new(new(AllNodes: true), ["qualification"], CheckpointsAfter: all.Value.CheckpointsAfter), cancellationToken);
                    all.IsSuccess.ShouldBeTrue(); allRecords.AddRange(all.Value.Checkpoints);
                    (++allPages).ShouldBeLessThanOrEqualTo(16);
                }

                allRecords.Count.ShouldBe(Streams + SharedResources);
                allRecords.Select(record => record.Id).Distinct().Count().ShouldBe(Streams + SharedResources);
                state = await RenewAsync(provider, state, cancellationToken);
                var writeAt = Stopwatch.GetTimestamp();
                var checkpoint = Row(state, clock, streamKeys[0], ++sequence, payloadBytes) with
                {
                    Kind = MetricsStorageRecordKind.Checkpoint, Id = MetricsStorageIdentity.CheckpointId(state.Generation, streamKeys[0])
                };

                var appended = Row(state, clock, MetricsStorageIdentity.Hash("write-probe", scale.ToString(CultureInfo.InvariantCulture)), ++sequence, payloadBytes);
                var write = await provider.WriteBatchAsync(new(state.WriterRunId, state.Generation, [checkpoint, appended], state.Token), cancellationToken);
                write.IsSuccess.ShouldBeTrue(); write.Value.Accepted.ShouldBe(2);
                var retry = await provider.WriteBatchAsync(new(state.WriterRunId, state.Generation, [checkpoint, appended], state.Token), cancellationToken);
                retry.IsSuccess.ShouldBeTrue(); retry.Value.Duplicates.ShouldBe(1); retry.Value.Rejected.ShouldBe(1);
                var writeMs = Stopwatch.GetElapsedTime(writeAt).TotalMilliseconds;
                double? bulkWriteMs = null;
                if (target == "sqlserver")
                {
                    var bulk = Enumerable.Range(0, 64).Select(index => Row(state, clock,
                        MetricsStorageIdentity.Hash("bulk-probe", scale.ToString(CultureInfo.InvariantCulture), index.ToString(CultureInfo.InvariantCulture)), ++sequence, payloadBytes))
                        .Concat(streamKeys.Take(5).Select(stream => Row(state, clock, stream, ++sequence, payloadBytes) with
                        {
                            Kind = MetricsStorageRecordKind.Checkpoint, Id = MetricsStorageIdentity.CheckpointId(state.Generation, stream)
                        })).ToArray();
                    var bulkAt = Stopwatch.GetTimestamp();
                    var bulkResult = await provider.WriteBatchAsync(new(state.WriterRunId, state.Generation, bulk, state.Token), cancellationToken);
                    bulkResult.IsSuccess.ShouldBeTrue(); bulkResult.Value.Accepted.ShouldBe(69);
                    var bulkRetry = await provider.WriteBatchAsync(new(state.WriterRunId, state.Generation, bulk, state.Token), cancellationToken);
                    bulkRetry.IsSuccess.ShouldBeTrue(); bulkRetry.Value.Duplicates.ShouldBe(64); bulkRetry.Value.Rejected.ShouldBe(5);
                    bulkWriteMs = Stopwatch.GetElapsedTime(bulkAt).TotalMilliseconds;
                }

                var multiWriter = await ProbeWritersAsync(provider, clock, nodes[0], nodes[1], writers[0], writers[1], scale, sequence + 1, payloadBytes, cancellationToken);
                sequence += 4;
                var plans = await accessProbe(state, streamKeys[0], cancellationToken);
                var heapBefore = GC.GetTotalMemory(true);
                for (var index = 0; index < 100; index++)
                {
                    var bounded = await provider.ReadHistoryAsync(new(state.Generation, streamKeys[index % Streams], now), cancellationToken);
                    bounded.IsSuccess.ShouldBeTrue(); bounded.Value.Examined.ShouldBeLessThanOrEqualTo(256);
                }

                var heapGrowth = GC.GetTotalMemory(true) - heapBefore;
                heapGrowth.ShouldBeLessThanOrEqualTo(67108864L);
                var foreground = await ForegroundAsync(provider, state, now, cancellationToken);
                if (provider is InMemoryMetricsStorageProvider memory) memory.EvictedRecords.ShouldBe(0);
                results.Add(new
                {
                    HistoryRecords = scale, ProductionWriteAndRetryMs = writeMs, BulkWriteAndRetryMs = bulkWriteMs, AdditionalProbeHistory = (results.Count + 1) * (target == "sqlserver" ? 65 : 1), Checkpoints = checkpointCount, PayloadBytes = payloadBytes,
                    LatestPoints = latest.Count, QueryRows = page.Value.Records.Count, QueryBytes = page.Value.Records.Sum(record => record.AccountedBytes),
                    ProbeElapsedMs = Stopwatch.GetElapsedTime(probeAt).TotalMilliseconds, HeapGrowthBytes = heapGrowth,
                    ManagedBytes = GC.GetTotalMemory(false), PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
                    Plans = plans, Foreground = foreground, MultiWriter = multiWriter
                });
                evidence["lastCompletedScale"] = scale;
                await SaveAsync(target, wide, evidence, cancellationToken);
            }

            var currentNow = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var empty = await provider.SweepAsync(new(state.Generation, clock.GetUtcNow().AddDays(-100).ToUnixTimeMilliseconds(), 32, false), cancellationToken);
            empty.IsSuccess.ShouldBeTrue(); empty.Value.Deleted.ShouldBe(0);
            var due = await provider.SweepAsync(new(state.Generation, currentNow, 32, false), cancellationToken);
            due.IsSuccess.ShouldBeTrue(); due.Value.Deleted.ShouldBeLessThanOrEqualTo(32);
            var clearAt = Stopwatch.GetTimestamp();
            state = await RenewAsync(provider, state, cancellationToken);
            var clear = await provider.ClearAsync(new(state.WriterRunId, state.Generation, Guid.NewGuid(), currentNow, state.Token), cancellationToken);
            clear.IsSuccess.ShouldBeTrue();
            var clearMs = Stopwatch.GetElapsedTime(clearAt).TotalMilliseconds;
            var old = Row(state, clock, streamKeys[0], ++sequence, payloadBytes);
            (await provider.WriteBatchAsync(new(state.WriterRunId, state.Generation, [old], state.Token), cancellationToken)).IsFailure.ShouldBeTrue();
            var reopened = await provider.OpenAsync(new(Guid.NewGuid()), cancellationToken);
            reopened.IsSuccess.ShouldBeTrue(); reopened.Value.Generation.ShouldBe(clear.Value.Generation);
            (await provider.ReadHistoryAsync(new(reopened.Value.Generation, streamKeys[0], currentNow), cancellationToken)).Value.Records.ShouldBeEmpty();
            var retiredBatch = await provider.SweepAsync(new(reopened.Value.Generation, currentNow, 32, true), cancellationToken);
            retiredBatch.IsSuccess.ShouldBeTrue(); retiredBatch.Value.Deleted.ShouldBeLessThanOrEqualTo(32);
            evidence["clearMs"] = clearMs; evidence["retiredBatch"] = retiredBatch.Value; evidence["expiredBatch"] = due.Value;
            evidence["qualified"] = !smoke && (wide || scales[^1] >= 5000000);
        }
        catch (Exception exception)
        {
            evidence["failure"] = exception.GetType().Name + ": " + exception.Message;
            throw;
        }
        finally
        {
            evidence["elapsedSeconds"] = Stopwatch.GetElapsedTime(began).TotalSeconds;
            evidence["finishedAtUtc"] = DateTimeOffset.UtcNow;
            await SaveAsync(target, wide, evidence, CancellationToken.None);
        }
    }

    private static async Task<object> ProbeWritersAsync(IMetricsStorageProvider provider, TimeProvider clock, NodeRun first, NodeRun second,
        MetricsStorageState firstState, MetricsStorageState secondState, int scale, int sequence, int payloadBytes, CancellationToken token)
    {
        var a = await RenewAsync(provider, firstState, token); var b = await RenewAsync(provider, secondState, token);
        var rows = new[] { Row(a, clock, MetricsStorageIdentity.Hash("concurrent-a", scale.ToString(CultureInfo.InvariantCulture)), sequence, payloadBytes) with { SourceKey = "lease_probe" },
            Row(b, clock, MetricsStorageIdentity.Hash("concurrent-b", scale.ToString(CultureInfo.InvariantCulture)), sequence + 1, payloadBytes) with { SourceKey = "lease_probe" } };

        var started = Stopwatch.GetTimestamp();
        var writes = await Task.WhenAll(provider.WriteBatchAsync(new(a.WriterRunId, a.Generation, [rows[0]], a.Token), token),
            provider.WriteBatchAsync(new(b.WriterRunId, b.Generation, [rows[1]], b.Token), token));
        writes.ShouldAllBe(result => result.IsSuccess && result.Value.Accepted == 1);
        var writerMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var protocol = new MetricsStorageProtocol(provider, new());
        var resource = MetricsStorageIdentity.Hash("takeover-at-scale", scale.ToString(CultureInfo.InvariantCulture));
        var request = new MetricsResourceLeaseRequest(first, a.Generation, a.Token, resource, "metrics", TimeSpan.FromSeconds(30), MetricsResourceLeaseAction.Acquire, Guid.NewGuid());
        var original = (await protocol.LeaseAsync(request, token)).Value.Lease;
        var owner = MetricsOwner.ForResource(resource); var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("takeover"), owner);
        var delayed = Row(a, clock, stream, sequence + 2, payloadBytes) with { SourceKey = "lease_probe", Kind = MetricsStorageRecordKind.Checkpoint,
            Id = MetricsStorageIdentity.CheckpointId(a.Generation, stream), OwnershipKind = MetricsOwnershipKind.SharedResource, OwnerKey = owner.Key,
            NodeId = "", NodeKey = "", RunId = Guid.Empty, ResourceId = resource, ResourceLeaseToken = original.Token, ResourceLeaseFence = original.Fence };

        (await protocol.LeaseAsync(request with { Action = MetricsResourceLeaseAction.Release, Fence = original.Fence }, token)).Value.Owned.ShouldBeFalse();
        var successor = (await protocol.LeaseAsync(request with { Collector = second, WriterToken = b.Token, Token = Guid.NewGuid() }, token)).Value.Lease;
        successor.Fence.ShouldBeGreaterThan(original.Fence);
        (await provider.WriteBatchAsync(new(a.WriterRunId, a.Generation, [delayed], a.Token), token)).Value.Rejected.ShouldBe(1);
        var accepted = delayed with { WriterRunId = b.WriterRunId, CollectedByRunId = b.WriterRunId, CollectedByNodeId = b.NodeId,
            CaptureSequence = sequence + 3, ResourceLeaseToken = successor.Token, ResourceLeaseFence = successor.Fence };

        (await provider.WriteBatchAsync(new(b.WriterRunId, b.Generation, [accepted], b.Token), token)).Value.Accepted.ShouldBe(1);
        return new { ConcurrentWriterMs = writerMs, LateResourceResultsRejected = 1, ResourceFence = successor.Fence };
    }

    private static int StreamFor(int index)
    {
        var owner = index / 256 % Runs;
        return owner * (Streams / Runs) + index % 256 % (Streams / Runs);
    }

    private static int FirstStreamRecords(int count) => count / (Runs * 256) * 52 + (Math.Min(256, count % (Runs * 256)) + 4) / 5;

    private static async Task<MetricsStorageState> RenewAsync(IMetricsStorageProvider provider, MetricsStorageState state, CancellationToken token)
    {
        var node = JsonSerializer.Deserialize<NodeRun>(state.MetadataJson);
        var result = await provider.OpenAsync(new(state.WriterRunId, node, state.Token), token);
        result.IsSuccess.ShouldBeTrue(); return result.Value;
    }

    private static MetricsStorageRecord Row(MetricsStorageState state, TimeProvider clock, string stream, int sequence, int payloadBytes)
    {
        var at = clock.GetUtcNow().AddSeconds(-1 - (sequence / Streams));
        if (!OwnerKeys.TryGetValue(state.WriterRunId, out var owner)) OwnerKeys[state.WriterRunId] = owner = (new MetricsOwner(MetricsOwnershipKind.NodeRun, state.NodeId, state.WriterRunId, string.Empty).Key, MetricsStorageIdentity.Hash("node", state.NodeId));
        var prefix = "{\"seed\":417029,\"value\":" + sequence.ToString(CultureInfo.InvariantCulture) + ",\"padding\":\"";
        var payload = prefix + new string('x', payloadBytes - prefix.Length - 2) + "\"}";
        return new()
        {
            Id = MetricsStorageIdentity.Hash(state.WriterRunId.ToString("N"), sequence.ToString(CultureInfo.InvariantCulture)),
            Generation = state.Generation, Kind = MetricsStorageRecordKind.History, SourceKey = "qualification", StreamKey = stream, Feature = "metrics",
            WriterRunId = state.WriterRunId, CaptureSequence = sequence, NodeId = state.NodeId, NodeKey = owner.Node,
            RunId = state.WriterRunId, OwnerKey = owner.Owner, CollectedByNodeId = state.NodeId, CollectedByRunId = state.WriterRunId, ObservedAt = at.ToUnixTimeMilliseconds(), ExpiresAt = at.AddDays(7).ToUnixTimeMilliseconds(),
            PayloadJson = payload, PayloadBytes = payloadBytes
        };
    }

    private static async Task WriteAsync(IMetricsStorageProvider provider, MetricsStorageState state, IReadOnlyList<MetricsStorageRecord> records, CancellationToken token,
        Func<IReadOnlyList<MetricsStorageRecord>, CancellationToken, Task> seed = null, IReadOnlyDictionary<Guid, MetricsStorageState> writers = null)
    {
        // The wide profile is byte-limited before it reaches the provider.
        var batch = new List<MetricsStorageRecord>(); long bytes = 0;
        foreach (var record in records)
        {
            if (batch.Count == 512 || bytes + record.AccountedBytes > 4194304)
            {
                await SendAsync(batch.ToArray());
                batch.Clear(); bytes = 0;
            }

            batch.Add(record); bytes += record.AccountedBytes;
        }

        if (batch.Count > 0)
        {
            await SendAsync(batch.ToArray());
        }

        async Task SendAsync(IReadOnlyList<MetricsStorageRecord> selected)
        {
            if (seed is not null)
            {
                await seed(selected, token);
                return;
            }

            foreach (var group in selected.GroupBy(record => record.WriterRunId))
            {
                var writer = await RenewAsync(provider, writers?.GetValueOrDefault(group.Key) ?? state, token);
                var rows = group.ToArray();
                var result = await provider.WriteBatchAsync(new(writer.WriterRunId, writer.Generation, rows, writer.Token), token);
                result.IsSuccess.ShouldBeTrue(); result.Value.Accepted.ShouldBe(rows.Length);
            }
        }
    }

    private static async Task<object> ForegroundAsync(IMetricsStorageProvider provider, MetricsStorageState state, long now, CancellationToken token)
    {
        using var meter = new Meter("bdk.metrics.qualification");
        var counter = meter.CreateCounter<long>("bdk_metrics_storage_qualification_recordings");
        long recordings = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) => { if (instrument.Meter.Name == meter.Name) owner.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref recordings, value));
        listener.Start();
        var results = new List<object>();
        for (var repeat = 0; repeat < 3; repeat++)
        {
            var baseline = Measure(counter);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var background = Task.Run(async () =>
            {
                started.SetResult();
                while (!stop.IsCancellationRequested)
                {
                    var result = await provider.SweepAsync(new(state.Generation, now, 32, false), stop.Token);
                    // SQL transports can return a failure result when the probe cancels an in-flight command.
                    if (stop.IsCancellationRequested) break;
                    result.IsSuccess.ShouldBeTrue();
                    await Task.Yield();
                }
            }, token);
            await started.Task;
            var busy = Measure(counter);
            stop.Cancel();
            try { await background; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

            (busy.P95 - baseline.P95).ShouldBeLessThanOrEqualTo(Math.Max(2, baseline.P95 * .05));
            (busy.P99 - baseline.P99).ShouldBeLessThanOrEqualTo(Math.Max(5, baseline.P99 * .10));
            results.Add(new { Repeat = repeat, Baseline = baseline, Busy = busy });
        }

        return results;
    }

    private static Latency Measure(Counter<long> counter)
    {
        var timings = new double[10000];
        for (var index = 0; index < timings.Length; index++)
        {
            var start = Stopwatch.GetTimestamp(); counter.Add(1); timings[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        Array.Sort(timings);
        return new(timings[9500], timings[9900]);
    }

    private static async Task SaveAsync(string target, bool wide, object evidence, CancellationToken token)
    {
        var directory = new DirectoryInfo(Environment.CurrentDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "bITdevKit.slnx"))) directory = directory.Parent;
        if (directory is null) throw new InvalidOperationException("Cannot locate qualification artifact root.");
        var output = Path.Combine(directory.FullName, "artifacts", "metrics-storage", "node-specific", "qualification", target);
        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(Path.Combine(output, wide ? "wide.json" : "standard.json"), JsonSerializer.Serialize(evidence, JsonOptions), token);
    }

    private static string RunGit(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("git", arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
        var result = process.StandardOutput.ReadToEnd(); process.WaitForExit(); return result.Trim();
    }

    private sealed record Latency(double P95, double P99);
}
