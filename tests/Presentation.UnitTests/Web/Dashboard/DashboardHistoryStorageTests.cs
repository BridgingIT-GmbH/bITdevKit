// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics.Metrics;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Storage;

/// <summary>Verifies incremental durable export without repeatedly encoding acknowledged chart history.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardHistoryStorageTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class DashboardHistoryStorageTests
{
    /// <summary>Acknowledgment filters historical payloads before encoding while an independent checkpoint remains pending.</summary>
    /// <example><code>tests.CapturePending_AcknowledgedHistory_DoesNotReadOldPayloadAgain();</code></example>
    [Fact]
    public void CapturePending_AcknowledgedHistory_DoesNotReadOldPayloadAgain()
    {
        var clock = new Clock();
        var history = new MetricsStorageHistory();
        var old = new EncodingProbe { At = clock.GetUtcNow() };
        var samples = new List<EncodingProbe> { old };
        var stream = MetricsStorageIdentity.Hash("diagnostics_jobs", "jobs", "samples");
        MetricsStorageSource sut = null;
        sut = new("diagnostics_jobs", _ => history.CapturePending("diagnostics_jobs", "jobs", samples, sample => sample.At, sut.GetHistoryWatermark(stream)),
            history.Restore, () => { history.Clear(); samples.Clear(); });

        var first = sut.Capture(clock.GetUtcNow());
        sut.Capture(clock.GetUtcNow()).Select(point => point.PayloadJson).ShouldBe(first.Select(point => point.PayloadJson));
        old.Reads.ShouldBe(2);
        sut.CompleteCapture(first.Where(point => point.Kind == MetricsStorageRecordKind.History).ToArray());
        old.ThrowOnRead = true;

        var pending = sut.Capture(clock.GetUtcNow());

        old.Reads.ShouldBe(2);
        pending.Single().Kind.ShouldBe(MetricsStorageRecordKind.Checkpoint);
        pending.Single().ObservedAtUtc.ShouldBe(old.At);
        sut.CompleteCapture(pending);
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));
        samples.Add(new() { At = clock.GetUtcNow() });
        var resumed = sut.Capture(clock.GetUtcNow());
        resumed.Single(point => point.Kind == MetricsStorageRecordKind.History).ObservedAtUtc.ShouldBe(clock.GetUtcNow());
        old.Reads.ShouldBe(2);
        resumed.ShouldAllBe(point => point.Owner == null && point.StreamKey == stream);
        sut.Reset();
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        samples.Add(new() { At = old.At });
        sut.Capture(clock.GetUtcNow()).Single(point => point.Kind == MetricsStorageRecordKind.History).ObservedAtUtc.ShouldBe(old.At);
    }

    /// <summary>System history keeps original timestamps, collection epochs, and default ownership through incremental capture.</summary>
    /// <example><code>tests.Capture_SystemHistory_PreservesEpochsAndResumesAfterReset();</code></example>
    [Fact]
    public void Capture_SystemHistory_PreservesEpochsAndResumesAfterReset()
    {
        var clock = new Clock();
        var control = new MetricsControl(new(), new(), clock);
        var runtime = Substitute.For<IDotNetMetricsSnapshotService>();
        runtime.GetSnapshot().Returns(new DotNetMetricsSnapshotModel());
        using var sut = new DashboardSystemHistory(runtime, timeProvider: clock, control: control);
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = sut.Capture(clock.GetUtcNow());
        var history = first.Where(point => point.Kind == MetricsStorageRecordKind.History).ToArray();
        history.Length.ShouldBe(2);
        history.ShouldAllBe(point => point.Owner == null && point.CapturedCollectionVersion == 0);
        history.Select(point => point.ObservedAtUtc).ShouldBe(new[] { clock.GetUtcNow().AddSeconds(-1), clock.GetUtcNow() });

        sut.CompleteCapture(first.Where(point => point.Kind == MetricsStorageRecordKind.Checkpoint).ToArray());
        sut.Capture(clock.GetUtcNow()).Where(point => point.Kind == MetricsStorageRecordKind.History).Select(point => point.PayloadJson).ShouldBe(history.Select(point => point.PayloadJson));
        sut.CompleteCapture(history);
        sut.Capture(clock.GetUtcNow()).Where(point => point.Kind == MetricsStorageRecordKind.History).ShouldBeEmpty();
        control.AdvanceCollectionVersion();
        clock.Advance(TimeSpan.FromSeconds(1));
        var resumed = sut.Capture(clock.GetUtcNow()).Single(point => point.Kind == MetricsStorageRecordKind.History);
        resumed.ObservedAtUtc.ShouldBe(clock.GetUtcNow());
        resumed.CapturedCollectionVersion.ShouldBe(control.GetState().CollectionVersion);
        resumed.StreamKey.ShouldBe(history[0].StreamKey);
        resumed.Owner.ShouldBeNull();
        sut.Reset();
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Capture(clock.GetUtcNow()).Single(point => point.Kind == MetricsStorageRecordKind.History).ObservedAtUtc.ShouldBe(clock.GetUtcNow());
    }

    /// <summary>Diagnostics retry unacknowledged points, retain display history, and clear their export baseline on reset.</summary>
    /// <example><code>tests.Capture_DiagnosticsHistory_PreservesPendingPointsAndDisplayHistory();</code></example>
    [Fact]
    public void Capture_DiagnosticsHistory_PreservesPendingPointsAndDisplayHistory()
    {
        var clock = new Clock();
        using var sut = new DashboardMetricsHistory([new("history_export_count", "Count")], clock, "jobs");
        clock.Advance(TimeSpan.FromSeconds(2));
        var first = sut.Capture(clock.GetUtcNow());
        var points = first.Where(point => point.Kind == MetricsStorageRecordKind.History).ToArray();
        points.Length.ShouldBe(2);
        points.ShouldAllBe(point => point.Owner == null && point.CapturedCollectionVersion == null);
        using var payload = JsonDocument.Parse(points[0].PayloadJson);
        payload.RootElement.GetProperty("at").GetDateTimeOffset().ShouldBe(points[0].ObservedAtUtc);
        payload.RootElement.GetProperty("values").GetProperty("history_export_count").GetDouble().ShouldBe(0);

        sut.CompleteCapture(first.Where(point => point.Kind == MetricsStorageRecordKind.Checkpoint).ToArray());
        sut.Capture(clock.GetUtcNow()).Where(point => point.Kind == MetricsStorageRecordKind.History).Select(point => point.PayloadJson).ShouldBe(points.Select(point => point.PayloadJson));
        sut.CompleteCapture(points);
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples").GetArrayLength().ShouldBe(2);
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Capture(clock.GetUtcNow()).Single(point => point.Kind == MetricsStorageRecordKind.History).ObservedAtUtc.ShouldBe(clock.GetUtcNow());
        sut.Reset();
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Capture(clock.GetUtcNow()).Single(point => point.Kind == MetricsStorageRecordKind.History).ObservedAtUtc.ShouldBe(clock.GetUtcNow());
    }

    /// <summary>Restored default-owner history advances the same cursor used by locally produced diagnostics.</summary>
    /// <example><code>tests.Capture_DiagnosticsRestore_ExportsOnlyNewIntervals();</code></example>
    [Fact]
    public void Capture_DiagnosticsRestore_ExportsOnlyNewIntervals()
    {
        var clock = new Clock();
        using var old = new DashboardMetricsHistory([new("history_restore_count", "Count")], clock, "jobs");
        clock.Advance(TimeSpan.FromSeconds(1));
        var records = old.Capture(clock.GetUtcNow()).Select(point => new MetricsStorageRecord
        {
            SourceKey = old.SourceKey, StreamKey = point.StreamKey, Feature = point.Feature, Kind = point.Kind,
            ObservedAt = point.ObservedAtUtc.ToUnixTimeMilliseconds(), PayloadJson = point.PayloadJson
        }).ToArray();
        using var sut = new DashboardMetricsHistory([new("history_restore_count", "Count")], clock, "jobs");

        sut.Restore(records);

        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Capture(clock.GetUtcNow()).Single(point => point.Kind == MetricsStorageRecordKind.History).ObservedAtUtc.ShouldBe(clock.GetUtcNow());
        JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples").GetArrayLength().ShouldBe(2);
    }

    /// <summary>Storage sources export fresh transfer values once while retaining acknowledged display intervals.</summary>
    /// <example><code>tests.Capture_StorageTransfers_ExportsOnlyNewIntervals("blobs", "blobstorage", "download", "upload");</code></example>
    [Theory]
    [InlineData("blobs", "blobstorage", "download", "upload")]
    [InlineData("documents", "documentstorage", "get-many", "upsert-many")]
    [InlineData("files", "filestorage", "read", "write")]
    public void Capture_StorageTransfers_ExportsOnlyNewIntervals(string feature, string metricFeature, string read, string write)
    {
        var clock = new Clock();
        using var sut = new StorageDashboardMetrics(feature, clock);
        using var meter = new Meter(BridgingIT.DevKit.Common.Metrics.MeterName);
        var prefix = "bdk_" + metricFeature + "_";
        var bytes = meter.CreateCounter<long>(prefix + "bytes");
        var items = meter.CreateCounter<long>(prefix + "items");
        var speed = meter.CreateHistogram<double>(prefix + "bytes_per_second");
        var duration = meter.CreateHistogram<double>(prefix + "operation_duration");
        var readTag = new KeyValuePair<string, object>("operation", read);
        var writeTag = new KeyValuePair<string, object>("operation", write);
        bytes.Add(2 * 1048576, readTag); bytes.Add(3 * 1048576, writeTag);
        items.Add(4, readTag); items.Add(5, writeTag);
        speed.Record(6 * 1048576, readTag); speed.Record(7 * 1048576, writeTag);
        duration.Record(8, readTag); duration.Record(9, writeTag);
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = sut.Capture(clock.GetUtcNow());
        var point = first.Single(value => value.Kind == MetricsStorageRecordKind.History);
        using var payload = JsonDocument.Parse(point.PayloadJson);
        var values = payload.RootElement;
        values.GetProperty("at").GetDateTimeOffset().ShouldBe(clock.GetUtcNow());
        values.GetProperty("readMiBPerSecond").GetDouble().ShouldBe(2);
        values.GetProperty("writeMiBPerSecond").GetDouble().ShouldBe(3);
        values.GetProperty("readItems").GetDouble().ShouldBe(4);
        values.GetProperty("writeItems").GetDouble().ShouldBe(5);
        values.GetProperty("readSpeedMiBPerSecond").GetDouble().ShouldBe(6);
        values.GetProperty("writeSpeedMiBPerSecond").GetDouble().ShouldBe(7);
        values.GetProperty("readLatencyMs").GetDouble().ShouldBe(8);
        values.GetProperty("writeLatencyMs").GetDouble().ShouldBe(9);
        point.StreamKey.ShouldBe(MetricsStorageIdentity.Hash(sut.SourceKey, metricFeature, "samples"));
        point.Owner.ShouldBeNull();
        point.CapturedCollectionVersion.ShouldBeNull();
        sut.Capture(clock.GetUtcNow()).Single(value => value.Kind == MetricsStorageRecordKind.History).PayloadJson.ShouldBe(point.PayloadJson);

        sut.CompleteCapture(first.Where(value => value.Kind == MetricsStorageRecordKind.History).ToArray());

        sut.Capture(clock.GetUtcNow()).Single().Kind.ShouldBe(MetricsStorageRecordKind.Checkpoint);
        sut.CompleteCapture(first.Where(value => value.Kind == MetricsStorageRecordKind.Checkpoint).ToArray());
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        bytes.Add(1048576, writeTag);
        clock.Advance(TimeSpan.FromSeconds(1));
        var resumed = sut.Capture(clock.GetUtcNow()).Single(value => value.Kind == MetricsStorageRecordKind.History);
        resumed.ObservedAtUtc.ShouldBe(clock.GetUtcNow());
        using var resumedPayload = JsonDocument.Parse(resumed.PayloadJson);
        resumedPayload.RootElement.GetProperty("writeMiBPerSecond").GetDouble().ShouldBe(1);
        JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples").GetArrayLength().ShouldBe(2);
        sut.Reset();
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Capture(clock.GetUtcNow()).Single(value => value.Kind == MetricsStorageRecordKind.History).ObservedAtUtc.ShouldBe(clock.GetUtcNow());
    }

    /// <summary>A paused tail retains the last valid checkpoint without projecting missing intervals as completed work.</summary>
    /// <example><code>tests.Capture_PausedTail_PreservesIndependentCheckpointAndDisplay(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Capture_PausedTail_PreservesIndependentCheckpointAndDisplay(bool storage)
    {
        var clock = new Clock();
        var control = new MetricsControl(new(), new(), clock);
        using var diagnostics = new DashboardMetricsHistory([new("history_pause_count", "Count")], clock, "jobs", control);
        using var transfers = new StorageDashboardMetrics("files", clock, control);
        IMetricsStorageSource sut = storage ? transfers : diagnostics;
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = sut.Capture(clock.GetUtcNow());
        var point = first.Single(value => value.Kind == MetricsStorageRecordKind.History);
        sut.CompleteCapture([point]);
        control.Disable(MetricsActivity.Collection);
        clock.Advance(TimeSpan.FromSeconds(2));
        control.Enable(MetricsActivity.Collection);

        var checkpoint = sut.Capture(clock.GetUtcNow()).Single();

        checkpoint.Kind.ShouldBe(MetricsStorageRecordKind.Checkpoint);
        checkpoint.ObservedAtUtc.ShouldBe(point.ObservedAtUtc);
        checkpoint.PayloadJson.ShouldBe(first.Single(value => value.Kind == MetricsStorageRecordKind.Checkpoint).PayloadJson);
        checkpoint.Owner.ShouldBeNull();
        checkpoint.CapturedCollectionVersion.ShouldBeNull();
        var display = JsonSerializer.SerializeToElement(storage ? transfers.Snapshot() : diagnostics.Snapshot()).GetProperty("samples");
        display.GetArrayLength().ShouldBe(1);
        display[0].GetProperty("at").GetDateTimeOffset().ShouldBe(point.ObservedAtUtc);
        sut.CompleteCapture([checkpoint]);
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));
        var resumed = sut.Capture(clock.GetUtcNow()).Single(value => value.Kind == MetricsStorageRecordKind.History);
        resumed.ObservedAtUtc.ShouldBe(clock.GetUtcNow());
        display = JsonSerializer.SerializeToElement(storage ? transfers.Snapshot() : diagnostics.Snapshot()).GetProperty("samples");
        display.GetArrayLength().ShouldBe(3);
        display[1].GetProperty("__gap").GetBoolean().ShouldBeTrue();
        display[2].GetProperty("at").GetDateTimeOffset().ShouldBe(resumed.ObservedAtUtc);
    }

    /// <summary>Restored future observations keep their checkpoint even when the local projection is entirely acknowledged.</summary>
    /// <example><code>tests.Capture_RestoredFuture_KeepsLatestCheckpointWithoutReplayingLocalHistory(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Capture_RestoredFuture_KeepsLatestCheckpointWithoutReplayingLocalHistory(bool storage)
    {
        var clock = new Clock();
        using var diagnostics = new DashboardMetricsHistory([new("history_future_count", "Count")], clock, "jobs");
        using var transfers = new StorageDashboardMetrics("files", clock);
        IMetricsStorageSource sut = storage ? transfers : diagnostics;
        clock.Advance(TimeSpan.FromSeconds(1));
        var point = sut.Capture(clock.GetUtcNow()).Single(value => value.Kind == MetricsStorageRecordKind.History);
        var future = clock.GetUtcNow().AddSeconds(10);
        using var original = JsonDocument.Parse(point.PayloadJson);
        var payload = original.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
        payload["at"] = JsonSerializer.SerializeToElement(future);
        sut.Restore([new MetricsStorageRecord
        {
            SourceKey = sut.SourceKey, StreamKey = point.StreamKey, Feature = point.Feature, Kind = MetricsStorageRecordKind.History,
            ObservedAt = future.ToUnixTimeMilliseconds(), PayloadJson = JsonSerializer.Serialize(payload)
        }]);

        var checkpoint = sut.Capture(clock.GetUtcNow()).Single();

        checkpoint.Kind.ShouldBe(MetricsStorageRecordKind.Checkpoint);
        checkpoint.ObservedAtUtc.ShouldBe(future);
        using var latest = JsonDocument.Parse(checkpoint.PayloadJson);
        latest.RootElement.GetProperty("Latest").GetDateTimeOffset().ShouldBe(future);
        sut.CompleteCapture([checkpoint]);
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        var display = JsonSerializer.SerializeToElement(storage ? transfers.Snapshot() : diagnostics.Snapshot()).GetProperty("samples");
        display.EnumerateArray().Where(sample => !sample.TryGetProperty("__gap", out _)).Select(sample => sample.GetProperty("at").GetDateTimeOffset())
            .ShouldBe(new[] { point.ObservedAtUtc, clock.GetUtcNow(), future });
    }

    /// <summary>Counts serializer reads and can reject a repeated read of an acknowledged payload.</summary>
    /// <example><code>var point = new EncodingProbe { At = clock.GetUtcNow() };</code></example>
    public sealed class EncodingProbe
    {
        /// <summary>Gets the completed point timestamp without inspecting its payload.</summary>
        /// <example><code>var at = point.At;</code></example>
        public DateTimeOffset At { get; init; }

        /// <summary>Gets how many times the payload was encoded.</summary>
        /// <example><code>point.Reads.ShouldBe(1);</code></example>
        [JsonIgnore]
        public int Reads { get; private set; }

        /// <summary>Gets or sets whether reading the payload must fail.</summary>
        /// <example><code>point.ThrowOnRead = true;</code></example>
        [JsonIgnore]
        public bool ThrowOnRead { get; set; }

        /// <summary>Gets a payload value while detecting an unwanted repeated encoding.</summary>
        /// <example><code>var value = point.Value;</code></example>
        public double Value
        {
            get
            {
                this.Reads++;
                if (this.ThrowOnRead) throw new InvalidOperationException("Acknowledged payload must not be encoded again.");
                return 1;
            }
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        private TimerCallback callback;

        public override DateTimeOffset GetUtcNow() => this.now;

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            this.callback = callback;
            callback(state);
            return new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Advance(TimeSpan duration)
        {
            this.now += duration;
            this.callback?.Invoke(null);
        }
    }
}
