// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Database.Metrics;

using System.Diagnostics.Metrics;
using System.Text.Json;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises the database worker with a controlled clock, real ownership and a recording reader.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsCollectionTests</code></example>
public sealed class DatabaseMetricsCollectionTests
{
    /// <summary>Only a due read produces a Trace entry when the worker polls twice at the same time.</summary>
    /// <example><code>dotnet test --filter CollectAsync_SecondPollBeforeDeadline_LogsOnlyPublishedSnapshot</code></example>
    [Fact]
    public async Task CollectAsync_SecondPollBeforeDeadline_LogsOnlyPublishedSnapshot()
    {
        var logger = Substitute.For<ILogger<DatabaseMetricsCollectionCoordinator>>();
        logger.IsEnabled(LogLevel.Trace).Returns(true);
        await using var host = CreateHost(new Reader(), new FakeTimeProvider(), logger: logger);
        var sut = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        var resource = sut.GetResources().Single();
        await host.GetRequiredService<MetricsResourceCoordinator>().RenewAsync();

        await sut.CollectAsync(resource);
        await sut.CollectAsync(resource);

        var entry = logger.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(ILogger.Log)).GetArguments();
        entry[0].ShouldBe(LogLevel.Trace);
        var properties = (IReadOnlyList<KeyValuePair<string, object>>)entry[2];
        properties.ShouldContain(property => property.Key == "LogKey" && Equals(property.Value, "MTR"));
        entry[2].ToString().ShouldContain(resource);
    }

    /// <summary>Keeps independent cadence and captures sparse history once.</summary>
    /// <example><code>await tests.Collect_SchedulesRateAndSizeIndependently();</code></example>
    [Fact]
    public async Task Collect_SchedulesRateAndSizeIndependently()
    {
        var reader = new Reader();
        var clock = new FakeTimeProvider();
        await using var host = CreateHost(reader, clock);
        var sut = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        var resource = sut.GetResources().Single();
        var leases = host.GetRequiredService<MetricsResourceCoordinator>();
        var snapshots = host.GetRequiredService<DatabaseMetricsSnapshotService>();
        var first = clock.GetUtcNow();
        for (var tick = 0; tick <= 30; tick++)
        {
            await leases.RenewAsync();
            await sut.CollectAsync(resource);
            await sut.CollectAsync(resource);
            if (tick != 30) clock.Advance(TimeSpan.FromSeconds(10));
        }

        reader.Calls.Count(r => r.Rates).ShouldBe(11);
        reader.Calls.Count(r => r.Sizes).ShouldBe(2);
        var pending = snapshots.Capture(clock.GetUtcNow());
        pending.Count.ShouldBe(12);
        var history = pending.Where(item => item.Kind == MetricsStorageRecordKind.History)
            .Select(item => JsonSerializer.Deserialize<DatabaseMetricsSnapshot>(item.PayloadJson)).ToArray();
        history[0].Values.Single(v => v.Name == "blocks_read_per_second").State.ShouldBe("baseline");
        history[0].Values.Single(v => v.Name == "size_bytes").ObservedAtUtc.ShouldBe(first);
        history[1].Values.Any(v => v.Name == "size_bytes").ShouldBeFalse();
        history[1].Values.Single(v => v.Name == "blocks_read_per_second").Value.ShouldBe(1d);
        snapshots.CompleteCapture(pending);
        snapshots.Capture(clock.GetUtcNow()).ShouldBeEmpty();

        var health = host.GetRequiredService<MetricsHealthRegistry>();
        var scheduled = health.Snapshot().Groups;
        var request = await leases.RequestCollectionAsync(DatabaseMetricCatalog.Feature, [resource]);
        request.IsSuccess.ShouldBeTrue();
        clock.Advance(TimeSpan.FromSeconds(10));
        await leases.RenewAsync();
        health.Snapshot().Groups.ShouldBe(scheduled);
        await sut.CollectAsync(resource);
        await sut.CollectAsync(resource);
        reader.Calls.Count.ShouldBe(12);
        reader.Calls.Last().Sizes.ShouldBeTrue();
        health.Snapshot().Groups.ShouldAllBe(group => group.LastSuccessAtUtc == clock.GetUtcNow() &&
            group.NextDueAtUtc == clock.GetUtcNow() + group.Interval);
        snapshots.Capture(clock.GetUtcNow()).All(o => o.CollectionRequestId == request.Value.RequestId).ShouldBeTrue();
        await host.GetRequiredService<MetricsStorageCoordinator>().CaptureAsync(default);
        await host.GetRequiredService<MetricsStorageCoordinator>().FlushAsync(default);
        var query = host.GetRequiredService<IMetricsStorageQueryService>();
        var result = await query.ReadAsync(new(new(AllNodes: true), ["database_metrics"], ["database_metrics"], ResourceIds: [resource]));
        result.IsSuccess.ShouldBeTrue();
        DatabaseMetricsSnapshot.TryRead(result.Value.Checkpoints.Single(), out var snapshot).ShouldBeTrue();
        snapshot.Descriptor.ResourceId.ShouldBe(resource);
        result.Value.History.Count.ShouldBe(1);
    }

    /// <summary>Fresh rates do not refresh failed size observations, and idle engine I/O is a successful sample.</summary>
    /// <example><code>await tests.Collect_RatesAndSizes_UseIndependentDeadlines();</code></example>
    [Fact]
    public async Task Collect_RatesAndSizes_UseIndependentDeadlines()
    {
        var clock = new FakeTimeProvider();
        var reader = new Reader();
        var instance = new Reader();
        await using var host = CreateHost(reader, clock, instance: instance);
        var sut = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        var leases = host.GetRequiredService<MetricsResourceCoordinator>();
        var health = host.GetRequiredService<MetricsHealthRegistry>();
        var snapshots = host.GetRequiredService<DatabaseMetricsSnapshotService>();
        var control = host.GetRequiredService<IMetricsControl>();
        var first = clock.GetUtcNow();
        await leases.RenewAsync();
        foreach (var resource in sut.GetResources()) await sut.CollectAsync(resource);
        var databaseId = reader.Calls.Single().Descriptor.ResourceId;
        var instanceId = instance.Calls.Single().Descriptor.ResourceId;
        MetricsGroupHealth Group(string id, string name) => health.Snapshot().Groups.Single(item => item.Key.ResourceId == id && item.Key.Group == name);
        DatabaseMetricValue Point(string id, string name) => snapshots.GetCurrent(leases.GetAuthority(id), control.GetState()).Values.Single(value => value.Name == name);
        health.Snapshot().Groups.Count.ShouldBe(3);
        Group(databaseId, "rates").State.ShouldBe(MetricsHealthState.WarmingUp);
        Group(databaseId, "sizes").State.ShouldBe(MetricsHealthState.Healthy);
        Group(instanceId, "rates").State.ShouldBe(MetricsHealthState.WarmingUp);

        reader.SizeFailure = "timeout";
        for (var tick = 1; tick <= 60; tick++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            await leases.RenewAsync();
            foreach (var resource in sut.GetResources()) await sut.CollectAsync(resource);
        }

        Group(databaseId, "rates").State.ShouldBe(MetricsHealthState.Healthy);
        Point(databaseId, "block_read_time_ms").Reason.ShouldBe("statistics-disabled");
        Group(instanceId, "rates").State.ShouldBe(MetricsHealthState.Healthy);
        var latency = Point(instanceId, "read_latency_ms");
        latency.Reason.ShouldBe("idle");
        latency.Value.ShouldBeNull();
        var sizes = Group(databaseId, "sizes");
        sizes.State.ShouldBe(MetricsHealthState.Degraded);
        sizes.Reason.ShouldBe("timeout");
        sizes.LastSuccessAtUtc.ShouldBe(first);
        clock.Advance(TimeSpan.FromTicks(1));
        Group(databaseId, "sizes").State.ShouldBe(MetricsHealthState.Stale);
        MetricsHealthPolicy.SummarizeCollector(health.Snapshot().Groups.Where(g => g.Key.ResourceId == databaseId)).ShouldBe(MetricsHealthState.Degraded);

        instance.Failure = "permission-denied";
        for (var tick = 1; tick <= 3; tick++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            await leases.RenewAsync();
        }

        await sut.CollectAsync(instanceId);
        Group(instanceId, "rates").State.ShouldBe(MetricsHealthState.Unavailable);
        Group(instanceId, "rates").Reason.ShouldBe("permission-denied");
    }

    /// <summary>Discard a successful result that arrived after the original authority expired.</summary>
    /// <example><code>await tests.Collect_ExpiredAuthority_RejectsLateSuccess();</code></example>
    [Fact]
    public async Task Collect_ExpiredAuthority_RejectsLateSuccess()
    {
        var clock = new FakeTimeProvider();
        var reader = new Reader { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = CreateHost(reader, clock);
        var sut = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        var leases = host.GetRequiredService<MetricsResourceCoordinator>();
        var resource = sut.GetResources().Single();
        await leases.RenewAsync();
        var work = sut.CollectAsync(resource);

        clock.Advance(leases.GetAuthority(resource).ValidFor);
        reader.Block.SetResult();
        await work;

        var groups = host.GetRequiredService<MetricsHealthRegistry>().Snapshot().Groups;
        groups.Count.ShouldBe(2);
        groups.ShouldAllBe(group => group.State == MetricsHealthState.Inactive && group.LastSuccessAtUtc == null);
    }

    /// <summary>Disabling either activity suppresses shared work and resets rate calculations across a pause.</summary>
    /// <example><code>await tests.Pause_DrainsAndRebaselines(MetricsActivity.Storage);</code></example>
    [Theory]
    [InlineData(MetricsActivity.Storage)]
    [InlineData(MetricsActivity.Collection)]
    public async Task Pause_DrainsAndRebaselines(MetricsActivity activity)
    {
        var clock = new FakeTimeProvider();
        var reader = new Reader();
        await using var host = CreateHost(reader, clock, enabled: false);
        var sut = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        var resource = sut.GetResources().Single();
        var control = host.GetRequiredService<MetricsControl>();
        var leases = host.GetRequiredService<MetricsResourceCoordinator>();
        await leases.RenewAsync();
        await sut.CollectAsync(resource);
        reader.Calls.ShouldBeEmpty();
        control.Enable();
        await leases.RenewAsync();
        await sut.CollectAsync(resource);

        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            await leases.RenewAsync();
        }

        reader.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = sut.CollectAsync(resource);
        await sut.CollectAsync(resource);
        reader.Calls.Count.ShouldBe(2);
        var drain = control.SuspendAsync(activity);
        drain.IsCompleted.ShouldBeFalse();
        reader.Block.SetResult();
        await blocked;
        using (await drain)
        {
            control.ApplyGlobal(activity, true);
            await sut.CollectAsync(resource);
            reader.Calls.Count.ShouldBe(2);
        }

        await sut.CollectAsync(resource);
        reader.Calls.Count.ShouldBe(3);
        var snapshots = host.GetRequiredService<DatabaseMetricsSnapshotService>();
        var sample = snapshots.GetCurrent(leases.GetAuthority(resource), control.GetState());
        sample.Values.Single(v => v.Name == "blocks_read_per_second").State.ShouldBe("baseline");
        snapshots.Capture(clock.GetUtcNow()).Count(item => item.Kind == MetricsStorageRecordKind.History).ShouldBe(2);
        control.ApplyGlobal(activity, false);
        await sut.CollectAsync(resource);
        reader.Calls.Count.ShouldBe(3);
    }

    /// <summary>A request received during a scheduled read requires its own subsequent measurement.</summary>
    /// <example><code>await tests.Collect_RequestDuringRead_QueuesOneFreshAttempt();</code></example>
    [Fact]
    public async Task Collect_RequestDuringRead_QueuesOneFreshAttempt()
    {
        var clock = new FakeTimeProvider();
        var reader = new Reader { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = CreateHost(reader, clock);
        var sut = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        var resource = sut.GetResources().Single();
        var leases = host.GetRequiredService<MetricsResourceCoordinator>();
        var snapshots = host.GetRequiredService<DatabaseMetricsSnapshotService>();
        await leases.RenewAsync();
        var scheduled = sut.CollectAsync(resource);
        var request = await leases.RequestCollectionAsync(DatabaseMetricCatalog.Feature, [resource]);
        request.IsSuccess.ShouldBeTrue();
        clock.Advance(TimeSpan.FromSeconds(10));
        await leases.RenewAsync();
        await sut.CollectAsync(resource);
        reader.Calls.Count.ShouldBe(1);
        reader.Block.SetResult();
        await scheduled;
        var original = snapshots.Capture(clock.GetUtcNow());
        original.Count.ShouldBe(2);
        original.ShouldAllBe(sample => sample.CollectionRequestId == null);
        snapshots.CompleteCapture(original);

        await sut.CollectAsync(resource);
        await sut.CollectAsync(resource);

        reader.Calls.Count.ShouldBe(2);
        reader.Calls.Last().Sizes.ShouldBeTrue();
        var manual = snapshots.Capture(clock.GetUtcNow());
        manual.Count.ShouldBe(2);
        manual.ShouldAllBe(sample => sample.CollectionRequestId == request.Value.RequestId);
    }

    /// <summary>A delayed result cannot restore data after a generation change.</summary>
    /// <example><code>await tests.Clear_RejectsLateCompletion();</code></example>
    [Fact]
    public async Task Clear_RejectsLateCompletion()
    {
        var clock = new FakeTimeProvider();
        var reader = new Reader { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = CreateHost(reader, clock);
        var sut = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        await host.GetRequiredService<MetricsResourceCoordinator>().RenewAsync();
        var work = sut.CollectAsync(sut.GetResources().Single());
        reader.Calls.Count.ShouldBe(1);
        var cleared = await host.GetRequiredService<MetricsStorageCoordinator>().ClearAsync(Guid.NewGuid());
        cleared.IsSuccess.ShouldBeTrue();
        reader.Block.SetResult();
        await work;
        host.GetRequiredService<DatabaseMetricsSnapshotService>().Capture(clock.GetUtcNow()).ShouldBeEmpty();
    }

    /// <summary>A failed read leaves a gap and retains the original checkpoint timestamp. Meter callbacks never read the database.</summary>
    /// <example><code>await tests.Gauges_OnlyExportFreshOwnedValues();</code></example>
    [Fact]
    public async Task Gauges_OnlyExportFreshOwnedValues()
    {
        var reader = new Reader();
        var clock = new FakeTimeProvider();
        await using var host = CreateHost(reader, clock);
        var sut = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        var publisher = host.GetRequiredService<DatabaseMetricsPublisher>();
        var leases = host.GetRequiredService<MetricsResourceCoordinator>();
        var resource = sut.GetResources().Single();
        var first = clock.GetUtcNow();
        await leases.RenewAsync();
        await sut.CollectAsync(resource);

        var observations = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == "bdk_database_size_bytes") owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            var fields = tags.ToArray();
            if (!fields.Any(t => t.Key == "resource_id" && Equals(t.Value, resource))) return;
            fields.Any(t => t.Key is "node_id" or "run_id").ShouldBeFalse();
            observations.Add(value);
        });
        listener.Start();
        listener.RecordObservableInstruments();
        observations.ShouldBe([2048d]);
        reader.Calls.Count.ShouldBe(1);

        reader.Failure = "timeout";
        (await leases.RequestCollectionAsync("database", [resource])).IsSuccess.ShouldBeTrue();
        clock.Advance(TimeSpan.FromSeconds(10));
        await leases.RenewAsync();
        await sut.CollectAsync(resource);
        var snapshots = host.GetRequiredService<DatabaseMetricsSnapshotService>();
        var checkpoint = snapshots.GetCurrent(leases.GetAuthority(resource), host.GetRequiredService<IMetricsControl>().GetState());
        var size = checkpoint.Values.Single(v => v.Name == "size_bytes");
        size.State.ShouldBe("stale");
        size.Value.ShouldBe(2048d);
        size.ObservedAtUtc.ShouldBe(first);
        var last = snapshots.Capture(clock.GetUtcNow()).Last();
        JsonSerializer.Deserialize<DatabaseMetricsSnapshot>(last.PayloadJson).Values.Single(v => v.Name == "size_bytes").Value.ShouldBeNull();
        listener.RecordObservableInstruments();
        observations.Count.ShouldBe(1);
        await leases.ReleaseAsync();
        listener.RecordObservableInstruments();
        publisher.Dispose();
        listener.RecordObservableInstruments();
        observations.Count.ShouldBe(1);
    }

    /// <summary>A delayed capture completion cannot consume newer points. Capacity and retention bound pending history.</summary>
    /// <example><code>await tests.Capture_LimitsPendingHistoryAndExpiresOldPoints();</code></example>
    [Fact]
    public async Task Capture_LimitsPendingHistoryAndExpiresOldPoints()
    {
        var clock = new FakeTimeProvider();
        await using var host = CreateHost(new Reader(), clock);
        var coordinator = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
        var resource = coordinator.GetResources().Single();
        var leases = host.GetRequiredService<MetricsResourceCoordinator>();
        await leases.RenewAsync();
        await coordinator.CollectAsync(resource);
        var control = host.GetRequiredService<IMetricsControl>().GetState();
        var authority = leases.GetAuthority(resource);
        var sample = host.GetRequiredService<DatabaseMetricsSnapshotService>().GetCurrent(authority, control);
        var sut = new DatabaseMetricsSnapshotService(new() { HistoryPoints = 2, Retention = TimeSpan.FromMinutes(1) });
        sut.Publish(sample, authority, control);
        var delayed = sut.Capture(clock.GetUtcNow());

        for (var i = 0; i < 2; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            sut.Publish(sample with { AttemptedAtUtc = clock.GetUtcNow() }, authority, control);
        }

        sut.CompleteCapture(delayed);
        var pending = sut.Capture(clock.GetUtcNow());
        pending.Count.ShouldBe(3);
        pending[1].ObservedAtUtc.ShouldBe(sample.AttemptedAtUtc.AddSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(59));
        sut.Capture(clock.GetUtcNow()).Count.ShouldBe(2);
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
    }

    private static ServiceProvider CreateHost(Reader reader, TimeProvider clock, bool enabled = true, Reader instance = null,
        ILogger<DatabaseMetricsCollectionCoordinator> logger = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddMetrics(m => m.Enabled(enabled));
        if (logger is not null) services.AddSingleton(logger);
        DatabaseMetricsRegistration.Register(services, "postgres", "database", new(), () => ("server", Guid.NewGuid().ToString("N")), () => reader);
        if (instance is not null) DatabaseMetricsRegistration.Register(services, "postgres", "instance", new(), () => ("server", null), () => instance);
        return services.BuildServiceProvider();
    }

    private sealed class Reader : IDatabaseMetricsReader
    {
        public readonly List<DatabaseMetricsReadRequest> Calls = [];
        public TaskCompletionSource Block;
        public string Failure;
        public string SizeFailure;

        /// <inheritdoc />
        public async Task<DatabaseMetricsReadResult> ReadAsync(DatabaseMetricsReadRequest request, CancellationToken cancellationToken = default)
        {
            this.Calls.Add(request);
            if (this.Block is not null) await this.Block.Task.WaitAsync(cancellationToken);
            if (this.Failure is not null) return DatabaseMetricsReadResult.Failed(request, this.Failure);
            var clock = request.TimeProvider;
            var at = clock.GetUtcNow();
            var stamp = clock.GetTimestamp();
            var groups = new List<DatabaseMetricsGroup>();
            if (request.Rates) groups.Add(request.Descriptor.Scope == "instance"
                ? new("rates", at, stamp, [new("engine", "epoch", Reads: 0, ReadBytes: 0, ReadMilliseconds: 0)])
                : new("rates", at, stamp, [new("db", "epoch", Reads: this.Calls.Count * 30, BufferHits: 4)], Timing: false));
            if (request.Sizes) groups.Add(new("sizes", at, stamp, Sizes: new Dictionary<string, long?> { ["size_bytes"] = 2048 }, Reason: this.SizeFailure));
            return new(request, groups);
        }
    }
}
