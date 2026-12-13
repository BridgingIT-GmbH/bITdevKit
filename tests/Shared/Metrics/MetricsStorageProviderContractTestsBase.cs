// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Tests.Metrics;

using System.Globalization;
using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using Shouldly;
using Xunit;

/// <summary>Exercises the identical bounded persistence protocol for every provider.</summary>
/// <example><code>public class ProviderTests : MetricsStorageProviderContractTestsBase;</code></example>
public abstract class MetricsStorageProviderContractTestsBase
{
    /// <summary>Creates a disposable real target with a controlled expiration clock.</summary>
    /// <example><code>var provider = await this.CreateProviderAsync(options, clock);</code></example>
    protected abstract Task<IMetricsStorageProvider> CreateProviderAsync(MetricsStorageOptions options, MetricsTestTimeProvider clock);

    /// <summary>Concurrent first insertions report one compare-exchange winner without treating a duplicate key as an outage.</summary>
    /// <example><code>await tests.State_ConcurrentInsert_ReportsOneWinner();</code></example>
    [Fact]
    public async Task State_ConcurrentInsert_ReportsOneWinner()
    {
        var clock = new MetricsTestTimeProvider();
        var sut = await this.CreateProviderAsync(new(), clock);
        var resource = MetricsStorageIdentity.Hash("concurrent-insert");
        var row = new MetricsStorageState
        {
            Id = MetricsStorageIdentity.ResourceStateId(resource), Kind = MetricsStorageStateKind.ResourceLease,
            ResourceId = resource, Feature = "metrics", Generation = 1,
            KeepUntil = clock.GetUtcNow().AddDays(7).ToUnixTimeMilliseconds(), ConcurrencyVersion = Guid.NewGuid()
        };

        var results = await Task.WhenAll(sut.CompareExchangeStateAsync(row, null), sut.CompareExchangeStateAsync(row with { ConcurrencyVersion = Guid.NewGuid() }, null));
        results.ShouldAllBe(result => result.IsSuccess);
        results.Count(result => result.Value).ShouldBe(1);
        (await sut.ReadStateAsync(row.Id)).Value.ShouldNotBeNull();
    }

    /// <summary>Writer admission preserves the original node fields, even when the optional report is unreadable.</summary>
    /// <example><code>await tests.Health_RunRenewalPreservesNodeAndCompareExchange();</code></example>
    [Fact]
    public async Task Health_RunRenewalPreservesNodeAndCompareExchange()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var identities = new TestNodeIdentityProvider(clock, "Worker West", "1.2.3", "worker_west");
        var node = identities.GetCurrent();
        var sut = await this.CreateProviderAsync(options, clock);
        var open = new MetricsStorageOpenRequest(node.RunId, node, Guid.NewGuid());
        var first = (await sut.OpenAsync(open)).Value;
        var legacy = (await sut.ReadStateAsync(first.Id)).Value;
        JsonSerializer.Deserialize<NodeRun>(legacy.MetadataJson).ShouldBe(node);
        MetricsHealthMetadata.TryRead(legacy, out _).ShouldBeFalse();
        var health = new MetricsHealthRegistry(new MetricsControl(new(), options, clock), new(), options, clock, identities);
        var key = new MetricsGroupKey("system", "runtime");
        health.RegisterGroup(key, TimeSpan.FromSeconds(1));
        health.CompleteAttempt(health.BeginAttempt(key), clock.GetUtcNow());
        health.RecordFailure("messaging", "definition-conflict");
        var status = new MetricsStorageStatus("Store", "degraded", first.Generation, 1, 4200, 0, null, "flush-failed")
        {
            OldestPendingAtUtc = clock.GetUtcNow(),
            FailureCount = 1,
            LastFailureReason = "flush-failed",
            LastFailureAtUtc = clock.GetUtcNow(),
            Health = MetricsHealthState.Degraded
        };
        var renewal = open with { HealthReport = health.RunReport(status) };

        (await sut.OpenAsync(renewal)).IsSuccess.ShouldBeTrue();
        var current = (await sut.ReadStateAsync(first.Id)).Value;
        current.Token.ShouldBe(first.Token);
        current.ConcurrencyVersion.ShouldNotBe(first.ConcurrencyVersion);
        JsonSerializer.Deserialize<NodeRun>(current.MetadataJson).ShouldBe(node);
        MetricsHealthMetadata.TryRead(current, out var report).ShouldBeTrue();
        report.Writer.Status.ShouldBe(status);
        report.Recordings.Single().Failure.ShouldBe("definition-conflict");
        report.Groups.Single().LastSuccessAtUtc.ShouldBe(clock.GetUtcNow());
        (await sut.CompareExchangeStateAsync(legacy with { ConcurrencyVersion = Guid.NewGuid() }, legacy.ConcurrencyVersion)).Value.ShouldBeFalse();

        using var encoded = JsonDocument.Parse(current.MetadataJson);
        var evidence = encoded.RootElement.GetProperty("healthV1").GetRawText();
        foreach (var invalid in new[]
        {
            "false", JsonSerializer.Serialize(new string('x', 16 * 1024)),
            evidence.Replace("\"Pending\":1", "\"Pending\":-1", StringComparison.Ordinal),
            evidence.Replace("\"State\":0,", "", StringComparison.Ordinal)
        })
        {
            var damaged = current with
            {
                MetadataJson = legacy.MetadataJson[..^1] + ",\"healthV1\":" + invalid + "}",
                ConcurrencyVersion = Guid.NewGuid()
            };
            (await sut.CompareExchangeStateAsync(damaged, current.ConcurrencyVersion)).Value.ShouldBeTrue();
            current = (await sut.ReadStateAsync(first.Id)).Value;
            JsonSerializer.Deserialize<NodeRun>(current.MetadataJson).ShouldBe(node);
            MetricsHealthMetadata.TryRead(current, out _).ShouldBeFalse();
        }

        (await sut.OpenAsync(renewal)).IsSuccess.ShouldBeTrue();
        var cleared = await sut.ClearAsync(new(node.RunId, first.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), first.Token));
        cleared.IsSuccess.ShouldBeTrue();
        (await sut.OpenAsync(renewal)).IsSuccess.ShouldBeTrue();
        var after = (await sut.ReadStateAsync(first.Id)).Value;
        after.Generation.ShouldBe(first.Generation + 1);
        JsonSerializer.Deserialize<NodeRun>(after.MetadataJson).ShouldBe(node);
        MetricsHealthMetadata.TryRead(after, out _).ShouldBeFalse();
    }

    /// <summary>State limits exclude oversized reports without breaking an otherwise valid writer renewal.</summary>
    /// <example><code>await tests.Health_WriterFitsTheConfiguredStateBudget();</code></example>
    [Fact]
    public async Task Health_WriterFitsTheConfiguredStateBudget()
    {
        var clock = new MetricsTestTimeProvider();
        var identities = new TestNodeIdentityProvider(clock);
        var node = identities.GetCurrent();
        var options = new MetricsStorageOptions
        {
            MaximumRecordBytes = MetricsStorageRecord.HeaderBytes + (2 * JsonSerializer.SerializeToUtf8Bytes(node).Length)
        };
        var sut = await this.CreateProviderAsync(options, clock);
        var open = new MetricsStorageOpenRequest(node.RunId, node, Guid.NewGuid());
        var first = (await sut.OpenAsync(open)).Value;
        var health = new MetricsHealthRegistry(new MetricsControl(new(), options, clock), new(), options, clock, identities);
        var report = health.RunReport(new MetricsStorageStatus("Store", "ready", first.Generation, 0, 0, 0, null, null));

        (await sut.OpenAsync(open with { HealthReport = report })).IsSuccess.ShouldBeTrue();
        var current = (await sut.ReadStateAsync(first.Id)).Value;

        (MetricsStorageRecord.HeaderBytes + 2 * current.MetadataBytes).ShouldBe(options.MaximumRecordBytes);
        JsonSerializer.Deserialize<NodeRun>(current.MetadataJson).ShouldBe(node);
        MetricsHealthMetadata.TryRead(current, out _).ShouldBeFalse();
    }

    /// <summary>Lease health coexists with manual work and cannot cross a handoff, even on a delayed renewal.</summary>
    /// <example><code>await tests.Health_ResourceRenewalPreservesRequestAndFencesFormerOwner();</code></example>
    [Fact]
    public async Task Health_ResourceRenewalPreservesRequestAndFencesFormerOwner()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var identities = new TestNodeIdentityProvider(clock);
        var node = identities.GetCurrent();
        var sut = await this.CreateProviderAsync(options, clock);
        var protocol = new MetricsStorageProtocol(sut, options);
        var session = (await sut.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var id = MetricsStorageIdentity.Hash("database", "documents");
        var acquire = new MetricsResourceLeaseRequest(node, session.Generation, session.Token, id, "documentstorage",
            options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid());
        var lease = (await protocol.LeaseAsync(acquire)).Value.Lease;
        var request = new MetricsResourceCollectionRequest(id, session.Generation, Guid.NewGuid(), TimeSpan.FromSeconds(60));
        (await protocol.RequestCollectionAsync(request)).Value.ShouldBe(request.RequestId);
        var pending = (await sut.ReadStateAsync(lease.Id)).Value;
        var health = new MetricsHealthRegistry(new MetricsControl(new(), options, clock), new(), options, clock, identities);
        var grant = new MetricsResourceAuthority(id, session.Generation, lease.Token, lease.Fence,
            clock.GetTimestamp(), options.ResourceLeaseDuration, request.RequestId);
        var key = new MetricsGroupKey("documentstorage", "usage", id);
        health.RegisterGroup(key, TimeSpan.FromSeconds(30));
        health.SetAuthority(grant);
        health.CompleteAttempt(health.BeginAttempt(key, grant), clock.GetUtcNow());
        var renew = acquire with { Action = MetricsResourceLeaseAction.Renew, Fence = lease.Fence, HealthReport = health.ResourceReport(grant) };

        (await protocol.LeaseAsync(renew)).Value.Owned.ShouldBeTrue();
        var current = (await sut.ReadStateAsync(lease.Id)).Value;
        current.PendingRequestId.ShouldBe(request.RequestId);
        current.RequestExpiresAt.ShouldBe(pending.RequestExpiresAt);
        current.RequestedAt.ShouldBe(pending.RequestedAt);
        MetricsHealthMetadata.TryRead(current, out var report).ShouldBeTrue();
        report.Groups.Single().Key.ShouldBe(key);
        report.Groups.Single().LastSuccessAtUtc.ShouldBe(clock.GetUtcNow());
        report.Writer.ShouldBeNull();
        var record = Record(node, session.Generation, clock, id, lease.Token, lease.Fence) with { CollectionRequestId = request.RequestId };
        (await sut.WriteBatchAsync(new(node.RunId, session.Generation, [record], session.Token))).Value.Accepted.ShouldBe(1);
        var completed = (await sut.ReadStateAsync(lease.Id)).Value;
        MetricsHealthMetadata.TryRead(completed, out _).ShouldBeTrue();
        (await protocol.LeaseAsync(renew)).Value.Owned.ShouldBeTrue();
        current = (await sut.ReadStateAsync(lease.Id)).Value;
        current.PendingRequestId.ShouldBeNull();
        current.CompletedRequestId.ShouldBe(request.RequestId);
        current.CompletedRequestAt.ShouldBe(completed.CompletedRequestAt);

        (await protocol.LeaseAsync(renew with { Action = MetricsResourceLeaseAction.Release })).IsSuccess.ShouldBeTrue();
        var other = Node("worker_east");
        var successor = (await sut.OpenAsync(new(other.RunId, other, Guid.NewGuid()))).Value;
        var takeover = acquire with { Collector = other, WriterToken = successor.Token, Token = Guid.NewGuid() };
        (await protocol.LeaseAsync(takeover)).Value.Owned.ShouldBeTrue();
        (await protocol.LeaseAsync(renew)).Value.Owned.ShouldBeFalse();
        var after = (await sut.ReadStateAsync(lease.Id)).Value;
        after.WriterRunId.ShouldBe(other.RunId);
        after.Fence.ShouldBeGreaterThan(lease.Fence);
        after.CompletedRequestId.ShouldBe(request.RequestId);
        MetricsHealthMetadata.TryRead(after, out _).ShouldBeFalse();
    }

    /// <summary>Proves retry-stable histories and exact descending keyset pages.</summary>
    /// <example><code>await tests.History_RetryAndPages_AreExact();</code></example>
    [Fact]
    public async Task History_RetryAndPages_AreExact()
    {
        var clock = new MetricsTestTimeProvider();
        var sut = await this.CreateProviderAsync(new(), clock);
        var run = Guid.NewGuid(); var state = (await sut.OpenAsync(new(run))).Value;
        var stream = MetricsStorageIdentity.Hash("orders");
        var records = Enumerable.Range(1, 7).Select(i => Record(state, clock, stream, i)).ToArray();
        (await sut.WriteBatchAsync(new(run, state.Generation, records, state.Token))).Value.Accepted.ShouldBe(7);
        (await sut.WriteBatchAsync(new(run, state.Generation, records, state.Token))).Value.Duplicates.ShouldBe(7);
        var collected = new List<string>(); string cursor = null;
        do
        {
            var page = await sut.ReadHistoryAsync(new(state.Generation, stream, clock.GetUtcNow().ToUnixTimeMilliseconds(), 2, cursor));
            page.IsSuccess.ShouldBeTrue(); page.Value.Examined.ShouldBeLessThanOrEqualTo(2);
            collected.AddRange(page.Value.Records.Select(r => r.Id)); cursor = page.Value.HasMore ? page.Value.Cursor : null;
        } while (cursor is not null);
        collected.ShouldBe(records.OrderByDescending(r => r.ObservedAt).ThenByDescending(r => r.Id).Select(r => r.Id));
        collected.Distinct().Count().ShouldBe(7);
    }

    /// <summary>Repairs adjacent missing and corrupt summaries by seeking raw observations in the same owned stream.</summary>
    /// <example><code>await suite.Window_MixedHistoryIsIsolatedAndBounded();</code></example>
    [Fact]
    public async Task Window_MixedHistoryIsIsolatedAndBounded()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var provider = await this.CreateProviderAsync(options, clock);
        var node = Node("worker_a");
        var state = (await provider.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var header = Record(node, state.Generation, clock);
        var end = header.ObservedAt / 60000 * 60000;
        var start = end - 1800000;
        var accumulator = new MetricsHistoryAccumulator();
        var rows = new List<MetricsStorageRecord> { header };
        for (var index = 0; index < 30; index++)
        {
            var time = start + 60000 * index + 123;
            var raw = header with
            {
                ObservedAt = time, Kind = MetricsStorageRecordKind.History,
                Id = MetricsStorageIdentity.Hash("sample", index.ToString(CultureInfo.InvariantCulture))
            };
            rows.Add(raw);
            if (index != 3) accumulator.Accumulate(raw, [new("cpu", time, 10, 60000)]);
        }

        foreach (var row in accumulator.CloseBefore(end).Where(row => row.StreamKey == MetricsStorageIdentity.SummaryStreamKey(header.StreamKey, 60)))
        {
            rows.Add(row.ObservedAt == start + 240000 ? row with { PayloadJson = "{}", PayloadBytes = 2 } : row);
        }

        var write = await provider.WriteBatchAsync(new(node.RunId, state.Generation, rows, state.Token));
        write.Value.Accepted.ShouldBe(rows.Count);
        var control = new MetricsControl(new(), options);
        var sut = new MetricsStorageQueryService(provider, options, control, clock);
        var request = new MetricsStorageReadQuery(new(node.NodeId), ["test_metrics"], ["test_metrics"]) { Window = new(start, end) };
        var result = (await sut.ReadAsync(request)).Value;
        result.Coverage.Coverage.ShouldBe("partial");
        result.Coverage.Reasons.ShouldContain("invalid-data");
        result.Summaries.Count.ShouldBe(28);
        result.History.Select(row => row.ObservedAt).Order().ShouldBe(new[] { start + 180123, start + 240123 });
        var series = MetricsHistorySeries.MergeSlices(result, row => [new("cpu", row.ObservedAt, 10, 60000)], out var gap);
        gap.ShouldBeFalse();
        series.Single().Points.Count.ShouldBe(30);
        var other = (await sut.ReadAsync(request with { Selection = new("worker_b") })).Value;
        other.History.ShouldBeEmpty();
        other.Summaries.ShouldBeEmpty();
        other.Coverage.Coverage.ShouldBe("empty");

        var limited = new MetricsStorageQueryService(provider, new() { QueryMaxPages = 1 }, control, clock);
        var partial = (await limited.ReadAsync(request)).Value;
        partial.Coverage.Reasons.ShouldContain("budget");
        partial.Summaries.ShouldBeEmpty();
    }

    /// <summary>Constrains payload reads before materialization, preserves continuation order, and rejects retired generations.</summary>
    /// <example><code>await suite.Window_RespectsRemainingBytesAndClear();</code></example>
    [Fact]
    public async Task Window_RespectsRemainingBytesAndClear()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var provider = await this.CreateProviderAsync(options, clock);
        var node = Node("worker_a");
        var state = (await provider.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var header = Record(node, state.Generation, clock);
        var end = header.ObservedAt;
        var first = header with
        {
            Id = MetricsStorageIdentity.Hash("sample", "1"), Kind = MetricsStorageRecordKind.History,
            ObservedAt = end - 2000, ExpiresAt = end + 1000
        };
        var last = first with { Id = MetricsStorageIdentity.Hash("sample", "2"), ObservedAt = end - 1000, ExpiresAt = header.ExpiresAt };
        var stored = await provider.WriteBatchAsync(new(node.RunId, state.Generation, [header, first, last], state.Token));
        stored.Value.Accepted.ShouldBe(3);

        var checkpoints = new MetricsCheckpointQuery(state.Generation, header.SourceKey, end) { RemainingBytes = header.AccountedBytes - 1 };
        var denied = (await provider.ReadCheckpointsAsync(checkpoints)).Value;
        denied.Records.ShouldBeEmpty();
        denied.BudgetLimited.ShouldBeTrue();

        var query = new MetricsHistoryQuery(state.Generation, header.StreamKey, end) { RemainingBytes = last.AccountedBytes };
        var page = (await provider.ReadHistoryAsync(query)).Value;
        page.Records.Single().Id.ShouldBe(last.Id);
        page.BudgetLimited.ShouldBeTrue();
        page.HasMore.ShouldBeTrue();
        page.Cursor.ShouldNotBeNullOrEmpty();
        var continued = query with { Cursor = page.Cursor };
        (await provider.ReadHistoryAsync(continued)).Value.Records.Single().Id.ShouldBe(first.Id);
        (await provider.ReadHistoryAsync(continued with { Cursor = "invalid" })).IsFailure.ShouldBeTrue();

        var limited = new MetricsStorageOptions { QueryCacheBytes = header.AccountedBytes + last.AccountedBytes };
        var control = new MetricsControl(new(), limited, clock);
        var sut = new MetricsStorageQueryService(provider, limited, control, clock);
        var request = new MetricsStorageReadQuery(new(node.NodeId), [header.SourceKey], [header.SourceKey]) { Window = new(end - 3000, end) };
        var result = (await sut.ReadAsync(request)).Value;
        result.Bytes.ShouldBe(limited.QueryCacheBytes);
        result.History.Single().Id.ShouldBe(last.Id);
        result.Coverage.Reasons.ShouldContain("budget");
        result.Coverage.Reasons.ShouldNotContain("invalid-data");
        control.Disable(MetricsActivity.Storage);
        (await sut.ReadAsync(request)).Value.Stale.ShouldBeTrue();
        control.Enable(MetricsActivity.Storage);

        clock.Advance(TimeSpan.FromSeconds(1));
        var cutoff = clock.GetUtcNow().ToUnixTimeMilliseconds();
        (await provider.ReadHistoryAsync(continued with { Now = cutoff })).Value.Records.ShouldBeEmpty();
        var clear = new MetricsStorageClearRequest(node.RunId, state.Generation, Guid.NewGuid(), cutoff, state.Token);
        (await provider.ClearAsync(clear)).IsSuccess.ShouldBeTrue();
        (await provider.ReadHistoryAsync(continued)).IsFailure.ShouldBeTrue();
        sut.Invalidate();
        var cleared = (await sut.ReadAsync(request)).Value;
        cleared.Generation.ShouldBe(state.Generation + 1);
        cleared.History.ShouldBeEmpty();
        cleared.Summaries.ShouldBeEmpty();
    }

    /// <summary>Preserves retries and checkpoint replacements when a bounded batch contains many streams.</summary>
    /// <example><code>await tests.Batch_ManyStreams_PreservesRetryAndCheckpointSemantics();</code></example>
    [Fact]
    public async Task Batch_ManyStreams_PreservesRetryAndCheckpointSemantics()
    {
        var clock = new MetricsTestTimeProvider();
        var sut = await this.CreateProviderAsync(new(), clock);
        var state = (await sut.OpenAsync(new(Guid.NewGuid()))).Value;
        var records = Enumerable.Range(1, 64).SelectMany(index =>
        {
            var stream = MetricsStorageIdentity.Hash("batch", index.ToString(CultureInfo.InvariantCulture));
            return new[] { Record(state, clock, stream, index), Record(state, clock, stream, index, MetricsStorageRecordKind.Checkpoint) };
        }).ToArray();
        var batch = new MetricsStorageBatch(state.WriterRunId, state.Generation, records, state.Token);

        var written = await sut.WriteBatchAsync(batch);
        written.IsSuccess.ShouldBeTrue(); written.Value.Accepted.ShouldBe(128);
        var retry = await sut.WriteBatchAsync(batch);
        retry.IsSuccess.ShouldBeTrue(); retry.Value.Duplicates.ShouldBe(64); retry.Value.Rejected.ShouldBe(64);
        var checkpoints = records.Where(record => record.Kind == MetricsStorageRecordKind.Checkpoint).Select(record => record with
        {
            CaptureSequence = record.CaptureSequence + 100, PayloadJson = "{\"v\":2}", PayloadBytes = 7
        }).ToArray();
        var updated = await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, checkpoints, state.Token));
        updated.IsSuccess.ShouldBeTrue(); updated.Value.Accepted.ShouldBe(64);
        var page = await sut.ReadCheckpointsAsync(new(state.Generation, "test_metrics", clock.GetUtcNow().ToUnixTimeMilliseconds(), 128));
        page.IsSuccess.ShouldBeTrue(); page.Value.Records.Count.ShouldBe(64);
        page.Value.Records.ShouldAllBe(record => record.PayloadJson == "{\"v\":2}");
        var history = await sut.ReadHistoryAsync(new(state.Generation, records[0].StreamKey, clock.GetUtcNow().ToUnixTimeMilliseconds()));
        history.Value.Records.ShouldHaveSingleItem().PayloadJson.ShouldBe(records[0].PayloadJson);
    }

    /// <summary>Rejects cursor reuse for a different exact selector.</summary>
    /// <example><code>await tests.History_CursorCannotCrossStreams();</code></example>
    [Fact]
    public async Task History_CursorCannotCrossStreams()
    {
        var clock = new MetricsTestTimeProvider(); var sut = await this.CreateProviderAsync(new(), clock);
        var run = Guid.NewGuid(); var state = (await sut.OpenAsync(new(run))).Value;
        var stream = MetricsStorageIdentity.Hash("first");
        await sut.WriteBatchAsync(new(run, state.Generation, [Record(state, clock, stream, 1), Record(state, clock, stream, 2)], state.Token));
        var first = (await sut.ReadHistoryAsync(new(state.Generation, stream, clock.GetUtcNow().ToUnixTimeMilliseconds(), 1))).Value;
        var invalid = await sut.ReadHistoryAsync(new(state.Generation, MetricsStorageIdentity.Hash("other"), clock.GetUtcNow().ToUnixTimeMilliseconds(), 1, first.Cursor));
        invalid.IsFailure.ShouldBeTrue();
    }

    /// <summary>Updates checkpoints monotonically and never sums a retry.</summary>
    /// <example><code>await tests.Checkpoint_RejectsOlderRevisions();</code></example>
    [Fact]
    public async Task Checkpoint_RejectsOlderRevisions()
    {
        var clock = new MetricsTestTimeProvider(); var sut = await this.CreateProviderAsync(new(), clock);
        var run = Guid.NewGuid(); var state = (await sut.OpenAsync(new(run))).Value; var stream = MetricsStorageIdentity.Hash("counter");
        var latest = Record(state, clock, stream, 20, MetricsStorageRecordKind.Checkpoint);
        (await sut.WriteBatchAsync(new(run, state.Generation, [latest], state.Token))).IsSuccess.ShouldBeTrue();
        (await sut.WriteBatchAsync(new(run, state.Generation, [Record(state, clock, stream, 3, MetricsStorageRecordKind.Checkpoint)], state.Token))).Value.Rejected.ShouldBe(1);
        var page = (await sut.ReadCheckpointsAsync(new(state.Generation, "test_metrics", clock.GetUtcNow().ToUnixTimeMilliseconds()))).Value;
        page.Records.ShouldHaveSingleItem(); page.Records[0].PayloadJson.ShouldBe(latest.PayloadJson);
    }

    /// <summary>Preserves independent writers and their retained observations under one clear generation.</summary>
    /// <example><code>await tests.ConcurrentRuns_PreservePreviousWriterWithoutClearing();</code></example>
    [Fact]
    public async Task ConcurrentRuns_PreservePreviousWriterWithoutClearing()
    {
        var clock = new MetricsTestTimeProvider(); var sut = await this.CreateProviderAsync(new(), clock);
        var old = (await sut.OpenAsync(new(Guid.NewGuid()))).Value; var stream = MetricsStorageIdentity.Hash("counter");
        await sut.WriteBatchAsync(new(old.WriterRunId, old.Generation, [Record(old, clock, stream, 1)], old.Token));
        var current = (await sut.OpenAsync(new(Guid.NewGuid()))).Value;
        current.Generation.ShouldBe(old.Generation);
        (await sut.WriteBatchAsync(new(old.WriterRunId, old.Generation, [Record(old, clock, stream, 2)], old.Token))).IsSuccess.ShouldBeTrue();
        (await sut.ReadHistoryAsync(new(current.Generation, stream, clock.GetUtcNow().ToUnixTimeMilliseconds()))).Value.Records.Count.ShouldBe(2);
    }

    /// <summary>Advances clear once, hides retired rows immediately, and deletes them in batches.</summary>
    /// <example><code>await tests.Clear_IsIdempotentAndRejectsOldBatches();</code></example>
    [Fact]
    public async Task Clear_IsIdempotentAndRejectsOldBatches()
    {
        var clock = new MetricsTestTimeProvider(); var sut = await this.CreateProviderAsync(new(), clock);
        var state = (await sut.OpenAsync(new(Guid.NewGuid()))).Value; var stream = MetricsStorageIdentity.Hash("counter");
        var records = Enumerable.Range(1, 3).Select(i => Record(state, clock, stream, i)).ToArray();
        await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, records, state.Token));
        var request = new MetricsStorageClearRequest(state.WriterRunId, state.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), state.Token);
        var next = (await sut.ClearAsync(request)).Value;
        (await sut.ClearAsync(request)).Value.Generation.ShouldBe(next.Generation);
        next.Generation.ShouldBe(state.Generation + 1);
        (await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, records, state.Token))).IsFailure.ShouldBeTrue();
        (await sut.ReadHistoryAsync(new(next.Generation, stream, request.Now))).Value.Records.ShouldBeEmpty();
        var first = (await sut.SweepAsync(new(next.Generation, request.Now, 1, true))).Value;
        first.Deleted.ShouldBe(1); first.HasMore.ShouldBeTrue();
        (await sut.OpenAsync(new(state.WriterRunId))).Value.Generation.ShouldBe(next.Generation);
    }

    /// <summary>Omits expired points before maintenance and bounds deletion.</summary>
    /// <example><code>await tests.Expiry_IsObservationBasedAndImmediatelyInvisible();</code></example>
    [Fact]
    public async Task Expiry_IsObservationBasedAndImmediatelyInvisible()
    {
        var clock = new MetricsTestTimeProvider(); var sut = await this.CreateProviderAsync(new(), clock);
        var state = (await sut.OpenAsync(new(Guid.NewGuid()))).Value; var stream = MetricsStorageIdentity.Hash("counter");
        await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, [Record(state, clock, stream, 1), Record(state, clock, stream, 2)], state.Token));
        clock.Advance(TimeSpan.FromDays(8)); var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        (await sut.ReadHistoryAsync(new(state.Generation, stream, now))).Value.Records.ShouldBeEmpty();
        var swept = (await sut.SweepAsync(new(state.Generation, now, 1, false))).Value;
        (swept.Deleted + swept.MetadataDeleted).ShouldBe(1); swept.HasMore.ShouldBeTrue();
    }

    /// <summary>Rejects a malformed batch before any mutation.</summary>
    /// <example><code>await tests.InvalidBatch_IsAtomic();</code></example>
    [Fact]
    public async Task InvalidBatch_IsAtomic()
    {
        var clock = new MetricsTestTimeProvider(); var sut = await this.CreateProviderAsync(new(), clock);
        var state = (await sut.OpenAsync(new(Guid.NewGuid()))).Value; var stream = MetricsStorageIdentity.Hash("counter");
        var valid = Record(state, clock, stream, 1);
        (await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, [valid, valid with { Id = "invalid" }], state.Token))).IsFailure.ShouldBeTrue();
        (await sut.ReadHistoryAsync(new(state.Generation, stream, clock.GetUtcNow().ToUnixTimeMilliseconds()))).Value.Records.ShouldBeEmpty();
    }

    /// <summary>Treats repeated observation identities inside one batch as idempotent.</summary>
    /// <example><code>await tests.Batch_RepeatedHistoryIdentity_IsIdempotent();</code></example>
    [Fact]
    public async Task Batch_RepeatedHistoryIdentity_IsIdempotent()
    {
        var clock = new MetricsTestTimeProvider(); var sut = await this.CreateProviderAsync(new(), clock);
        var state = (await sut.OpenAsync(new(Guid.NewGuid()))).Value; var stream = MetricsStorageIdentity.Hash("duplicate-batch");
        var record = Record(state, clock, stream, 1);
        var result = await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, [record, record], state.Token));
        result.IsSuccess.ShouldBeTrue(); result.Value.Accepted.ShouldBe(1); result.Value.Duplicates.ShouldBe(1);
        (await sut.ReadHistoryAsync(new(state.Generation, stream, clock.GetUtcNow().ToUnixTimeMilliseconds()))).Value.Records.ShouldHaveSingleItem();
    }

    /// <summary>Continues from the last examined header when bytes end a page before its row limit.</summary>
    /// <example><code>await tests.History_ByteBoundedPages_DoNotSkipRecords();</code></example>
    [Fact]
    public async Task History_ByteBoundedPages_DoNotSkipRecords()
    {
        var clock = new MetricsTestTimeProvider();
        var sut = await this.CreateProviderAsync(new() { MaximumRecordBytes = 32768, ReadPageBytes = 32768 }, clock);
        var state = (await sut.OpenAsync(new(Guid.NewGuid()))).Value;
        var stream = MetricsStorageIdentity.Hash("wide-pages");
        var payload = "{\"padding\":\"" + new string('x', 8000) + "\"}";
        var records = Enumerable.Range(1, 5).Select(index => Record(state, clock, stream, index) with
        {
            PayloadJson = payload, PayloadBytes = Encoding.UTF8.GetByteCount(payload)
        }).ToArray();
        (await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, records, state.Token))).IsSuccess.ShouldBeTrue();
        var ids = new List<string>();
        string cursor = null;
        do
        {
            var result = await sut.ReadHistoryAsync(new(state.Generation, stream, clock.GetUtcNow().ToUnixTimeMilliseconds(), 256, cursor));
            result.IsSuccess.ShouldBeTrue();
            result.Value.Records.ShouldHaveSingleItem();
            result.Value.Records.Sum(record => record.AccountedBytes).ShouldBeLessThanOrEqualTo(32768L);
            ids.Add(result.Value.Records[0].Id);
            cursor = result.Value.HasMore ? result.Value.Cursor : null;
        } while (cursor is not null);
        ids.ShouldBe(records.OrderByDescending(record => record.ObservedAt).ThenByDescending(record => record.Id).Select(record => record.Id));
    }

    /// <summary>Reads every checkpoint exactly once using source and stream keyset boundaries.</summary>
    /// <example><code>await tests.Checkpoints_SourcePages_AreExact();</code></example>
    [Fact]
    public async Task Checkpoints_SourcePages_AreExact()
    {
        var clock = new MetricsTestTimeProvider();
        var sut = await this.CreateProviderAsync(new(), clock);
        var state = (await sut.OpenAsync(new(Guid.NewGuid()))).Value;
        var records = Enumerable.Range(1, 9).Select(index => Record(state, clock, MetricsStorageIdentity.Hash(index.ToString()), index, MetricsStorageRecordKind.Checkpoint)).ToArray();
        (await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, records, state.Token))).IsSuccess.ShouldBeTrue();
        var ids = new List<string>();
        string cursor = null;
        do
        {
            var result = await sut.ReadCheckpointsAsync(new(state.Generation, "test_metrics", clock.GetUtcNow().ToUnixTimeMilliseconds(), 2, cursor));
            result.IsSuccess.ShouldBeTrue();
            ids.AddRange(result.Value.Records.Select(record => record.Id));
            cursor = result.Value.HasMore ? result.Value.Cursor : null;
        } while (cursor is not null);
        ids.ShouldBe(records.OrderBy(record => record.StreamKey, StringComparer.Ordinal).Select(record => record.Id));
    }

    /// <summary>Two runs sharing one logical node retain separate contributions and neither fences the other.</summary>
    /// <example><code>await tests.Open_SameNodeTwoRuns_PreservesBothWriters();</code></example>
    [Fact]
    public async Task Open_SameNodeTwoRuns_PreservesBothWriters()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var sut = await this.CreateProviderAsync(options, clock);
        var first = Node("worker_a"); var second = Node("worker_a");
        var a = (await sut.OpenAsync(new(first.RunId, first, Guid.NewGuid()))).Value;
        var b = (await sut.OpenAsync(new(second.RunId, second, Guid.NewGuid()))).Value;
        (await sut.WriteBatchAsync(new(first.RunId, a.Generation, [Record(first, a.Generation, clock)], a.Token))).IsSuccess.ShouldBeTrue();
        (await sut.WriteBatchAsync(new(second.RunId, b.Generation, [Record(second, b.Generation, clock)], b.Token))).IsSuccess.ShouldBeTrue();
        var records = await sut.ReadCheckpointsAsync(new(a.Generation, "test_metrics", clock.GetUtcNow().ToUnixTimeMilliseconds(), NodeId: "worker_a"));
        records.IsSuccess.ShouldBeTrue();
        records.Value.Records.Count.ShouldBe(2);
        records.Value.Records.Select(record => record.RunId).Distinct().Count().ShouldBe(2);
        var metadata = await sut.ReadStatesAsync(new(MetricsStorageStateKind.RunWriter, clock.GetUtcNow().ToUnixTimeMilliseconds(), NodeId: "worker_a"));
        metadata.Value.Rows.Count.ShouldBe(2);
    }

    /// <summary>Takeover rejects a former collector's result without dropping unrelated node activity.</summary>
    /// <example><code>await tests.Lease_ExpiredOwner_CannotOverwriteSuccessor();</code></example>
    [Fact]
    public async Task Lease_ExpiredOwner_CannotOverwriteSuccessor()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var sut = await this.CreateProviderAsync(options, clock);
        var protocol = new MetricsStorageProtocol(sut, options);
        var first = Node("worker_a"); var second = Node("worker_b");
        var a = (await sut.OpenAsync(new(first.RunId, first, Guid.NewGuid()))).Value;
        var b = (await sut.OpenAsync(new(second.RunId, second, Guid.NewGuid()))).Value;
        var resource = MetricsStorageIdentity.Hash("database", "documents");
        var old = await protocol.LeaseAsync(new(first, a.Generation, a.Token, resource, "documentstorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()));
        old.IsSuccess.ShouldBeTrue(); old.Value.Owned.ShouldBeTrue();
        var denied = await protocol.LeaseAsync(new(second, b.Generation, b.Token, resource, "documentstorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()));
        denied.Value.Owned.ShouldBeFalse();
        var delayed = Record(first, a.Generation, clock, resource, old.Value.Lease.Token, old.Value.Lease.Fence);
        await protocol.LeaseAsync(new(first, a.Generation, a.Token, resource, "documentstorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Release, old.Value.Lease.Token, old.Value.Lease.Fence));
        var next = await protocol.LeaseAsync(new(second, b.Generation, b.Token, resource, "documentstorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()));
        next.Value.Owned.ShouldBeTrue(); next.Value.Lease.Fence.ShouldBeGreaterThan(old.Value.Lease.Fence);
        var result = await sut.WriteBatchAsync(new(first.RunId, a.Generation, [delayed, Record(first, a.Generation, clock)], a.Token));
        result.IsSuccess.ShouldBeTrue(); result.Value.Accepted.ShouldBe(1); result.Value.Rejected.ShouldBe(1);
        var accepted = await sut.WriteBatchAsync(new(second.RunId, b.Generation, [Record(second, b.Generation, clock, resource, next.Value.Lease.Token, next.Value.Lease.Fence)], b.Token));
        accepted.Value.Accepted.ShouldBe(1);
    }

    /// <summary>Retrying an older clear after another clear does not advance generation twice.</summary>
    /// <example><code>await tests.Clear_ReplayedAfterAnotherClear_UsesDurableReceipt();</code></example>
    [Fact]
    public async Task Clear_ReplayedAfterAnotherClear_UsesDurableReceipt()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var sut = await this.CreateProviderAsync(options, clock);
        var first = Node("worker_a"); var second = Node("worker_b");
        var a = (await sut.OpenAsync(new(first.RunId, first, Guid.NewGuid()))).Value;
        var b = (await sut.OpenAsync(new(second.RunId, second, Guid.NewGuid()))).Value;
        var clearA = new MetricsStorageClearRequest(first.RunId, a.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), a.Token);
        var cleared = await sut.ClearAsync(clearA);
        cleared.IsSuccess.ShouldBeTrue(); cleared.Value.Generation.ShouldBe(2);
        var late = await sut.WriteBatchAsync(new(first.RunId, a.Generation, [Record(first, a.Generation, clock)], a.Token));
        late.IsFailure.ShouldBeTrue();
        b = (await sut.OpenAsync(new(second.RunId, second, b.Token))).Value;
        var next = await sut.ClearAsync(new(second.RunId, b.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), b.Token));
        next.Value.Generation.ShouldBe(3);
        var retried = await sut.ClearAsync(clearA);
        retried.IsSuccess.ShouldBeTrue(); retried.Value.Generation.ShouldBe(3);
    }

    /// <summary>A pending request is acknowledged only by a fenced durable publication.</summary>
    /// <example><code>await tests.CollectionRequest_FencedPublication_AcknowledgesPendingWork();</code></example>
    [Fact]
    public async Task CollectionRequest_FencedPublication_AcknowledgesPendingWork()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var sut = await this.CreateProviderAsync(options, clock); var protocol = new MetricsStorageProtocol(sut, options);
        var node = Node("worker_a"); var session = (await sut.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var resource = MetricsStorageIdentity.Hash("database", "files");
        var lease = (await protocol.LeaseAsync(new(node, session.Generation, session.Token, resource, "filestorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()))).Value;
        var request = new MetricsResourceCollectionRequest(resource, session.Generation, Guid.NewGuid(), TimeSpan.FromSeconds(60));
        (await protocol.RequestCollectionAsync(request)).Value.ShouldBe(request.RequestId);
        var coalesced = await protocol.RequestCollectionAsync(request with { RequestId = Guid.NewGuid() });
        coalesced.Value.ShouldBe(request.RequestId);
        var record = Record(node, session.Generation, clock, resource, lease.Lease.Token, lease.Lease.Fence) with { CollectionRequestId = request.RequestId };

        (await sut.WriteBatchAsync(new(node.RunId, session.Generation, [record], session.Token))).Value.Accepted.ShouldBe(1);
        var metadata = (await sut.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(resource))).Value;
        metadata.PendingRequestId.ShouldBeNull(); metadata.CompletedRequestId.ShouldBe(request.RequestId);
    }

    private static NodeRun Node(string nodeId) => new NodeIdentityProvider().GetCurrent() with { NodeId = nodeId, RunId = Guid.NewGuid() };

    private static MetricsStorageRecord Record(NodeRun node, long generation, MetricsTestTimeProvider clock, string resource = null, Guid token = default, long fence = 0)
    {
        var owner = resource is null ? MetricsOwner.ForRun(node) : MetricsOwner.ForResource(resource);
        var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("test_metrics", "counter"), owner);
        var json = JsonSerializer.Serialize(10);
        return new()
        {
            Id = MetricsStorageIdentity.CheckpointId(generation, stream), Generation = generation, WriterRunId = node.RunId, CaptureSequence = 1,
            OwnershipKind = owner.Kind, OwnerKey = owner.Key, NodeId = owner.NodeId, RunId = owner.RunId, ResourceId = owner.ResourceId,
            NodeKey = resource is null ? MetricsStorageIdentity.Hash("node", node.NodeId) : string.Empty, CollectedByNodeId = node.NodeId, CollectedByRunId = node.RunId,
            ResourceLeaseToken = token, ResourceLeaseFence = fence, Kind = MetricsStorageRecordKind.Checkpoint, SourceKey = "test_metrics", Feature = "test",
            StreamKey = stream, PayloadJson = json, PayloadBytes = Encoding.UTF8.GetByteCount(json), ObservedAt = clock.GetUtcNow().ToUnixTimeMilliseconds(), ExpiresAt = clock.GetUtcNow().AddDays(7).ToUnixTimeMilliseconds()
        };
    }

    /// <summary>Builds a deterministic valid observation without provider-specific state.</summary>
    /// <example><code>var record = Record(state, clock, stream, 1);</code></example>
    public static MetricsStorageRecord Record(MetricsStorageState state, TimeProvider clock, string stream, int sequence, MetricsStorageRecordKind kind = MetricsStorageRecordKind.History)
    {
        var at = clock.GetUtcNow().AddMilliseconds(-100 + sequence / 2);
        var nodeId = string.IsNullOrEmpty(state.NodeId) ? "test_node" : state.NodeId;
        var owner = new MetricsOwner(MetricsOwnershipKind.NodeRun, nodeId, state.WriterRunId, string.Empty);
        var payload = "{\"Value\":" + sequence.ToString(CultureInfo.InvariantCulture) + "}";
        return new()
        {
            Id = kind == MetricsStorageRecordKind.Checkpoint ? MetricsStorageIdentity.CheckpointId(state.Generation, stream) : MetricsStorageIdentity.Hash(state.WriterRunId.ToString("N"), stream, sequence.ToString(CultureInfo.InvariantCulture)),
            Generation = state.Generation, Kind = kind, SourceKey = "test_metrics", StreamKey = stream, Feature = "test",
            WriterRunId = state.WriterRunId, CaptureSequence = sequence,
            NodeId = nodeId, NodeKey = MetricsStorageIdentity.Hash("node", nodeId), RunId = state.WriterRunId, OwnerKey = owner.Key,
            CollectedByNodeId = nodeId, CollectedByRunId = state.WriterRunId,
            ObservedAt = at.ToUnixTimeMilliseconds(), ExpiresAt = at.AddDays(7).ToUnixTimeMilliseconds(), PayloadJson = payload, PayloadBytes = Encoding.UTF8.GetByteCount(payload)
        };
    }
}
