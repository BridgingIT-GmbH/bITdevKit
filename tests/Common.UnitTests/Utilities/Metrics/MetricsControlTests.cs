// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies runtime switches, overlapping scopes, and background-work admission.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsControlTests</code></example>
public sealed class MetricsControlTests
{
    /// <summary>Delivered resumes cannot lift a local disable or active scope.</summary>
    /// <example><code>tests.GlobalResume_RespectsLocalOverridesAndScopes();</code></example>
    [Fact]
    public void GlobalResume_RespectsLocalOverridesAndScopes()
    {
        var sut = new MetricsControl(new(), new());
        sut.ApplyGlobal(MetricsActivity.All, false);
        sut.Enable(); sut.IsCollectionEnabled.ShouldBeFalse(); sut.IsStorageEnabled.ShouldBeFalse();
        sut.Disable(MetricsActivity.Collection);
        using (sut.Suspend(MetricsActivity.Storage))
        {
            sut.ApplyGlobal(MetricsActivity.All, true);
            sut.IsCollectionEnabled.ShouldBeFalse(); sut.IsStorageEnabled.ShouldBeFalse();
        }

        sut.IsStorageEnabled.ShouldBeTrue(); sut.IsCollectionEnabled.ShouldBeFalse();
        sut.Enable(MetricsActivity.Collection); sut.IsCollectionEnabled.ShouldBeTrue();
    }

    /// <summary>Joining processes have no inherited ad hoc policy.</summary>
    /// <example><code>tests.GlobalPause_NewProcess_UsesStartupDefaults();</code></example>
    [Fact]
    public void GlobalPause_NewProcess_UsesStartupDefaults()
    {
        var first = new MetricsControl(new(), new()); first.ApplyGlobal(MetricsActivity.All, false);
        var sut = new MetricsControl(new(), new());
        sut.IsCollectionEnabled.ShouldBeTrue(); sut.IsStorageEnabled.ShouldBeTrue();
        sut.GetState().GlobalCollection.ShouldBeNull(); sut.GetState().GlobalStorage.ShouldBeNull();
    }

    /// <summary>Paired up/down updates keep live work balanced on both sides of a collection pause.</summary>
    /// <example><code>tests.AddUpDownCounter_AcrossPause_PreservesCurrentWork();</code></example>
    [Fact]
    public void AddUpDownCounter_AcrossPause_PreservesCurrentWork()
    {
        var name = "bdk_jobs_current_" + Guid.NewGuid().ToString("N");
        long current = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) => { if (instrument.Name == name) owner.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<long>((_, value, _, _) => current += value);
        listener.Start();
        using var sut = new MetricsService();
        sut.AddUpDownCounter(name, 1);
        using (sut.Suspend(MetricsActivity.Collection))
        {
            sut.AddUpDownCounter(name, -1);
            current.ShouldBe(0);
            sut.AddUpDownCounter(name, 1);
        }

        sut.AddUpDownCounter(name, -1);
        current.ShouldBe(0);
    }

    /// <summary>Independent switches do not alter another activity or discard configuration.</summary>
    /// <example><code>tests.Disable_Collection_LeavesStorageEnabled();</code></example>
    [Fact]
    public void Disable_Collection_LeavesStorageEnabled()
    {
        var sut = new MetricsControl(new(), new());
        sut.Disable(MetricsActivity.Collection);
        sut.IsCollectionEnabled.ShouldBeFalse();
        sut.IsStorageEnabled.ShouldBeTrue();
        sut.Enable(MetricsActivity.Collection);
        sut.Disable(MetricsActivity.Storage);
        sut.IsCollectionEnabled.ShouldBeTrue();
        sut.IsStorageEnabled.ShouldBeFalse();
    }

    /// <summary>Out-of-order disposal cannot unpause another scope or override an explicit disable.</summary>
    /// <example><code>tests.Suspend_OverlappingScopes_RespectsRemainingOwners();</code></example>
    [Fact]
    public void Suspend_OverlappingScopes_RespectsRemainingOwners()
    {
        var sut = new MetricsControl(new(), new());
        var first = sut.Suspend();
        var second = sut.Suspend();
        first.Dispose(); first.Dispose();
        sut.Enable();
        sut.IsCollectionEnabled.ShouldBeFalse();
        sut.GetState().CollectionSuspensions.ShouldBe(1);
        sut.Disable(MetricsActivity.Storage);
        second.Dispose();
        sut.IsCollectionEnabled.ShouldBeTrue();
        sut.IsStorageEnabled.ShouldBeFalse();
    }

    /// <summary>An asynchronous pause waits for admitted work while refusing new work.</summary>
    /// <example><code>await tests.SuspendAsync_ActiveStorage_WaitsUntilIdle();</code></example>
    [Fact]
    public async Task SuspendAsync_ActiveStorage_WaitsUntilIdle()
    {
        var sut = new MetricsControl(new(), new());
        using var operation = sut.TryBeginOperation(MetricsActivity.Storage);
        var pending = sut.SuspendAsync().AsTask();
        pending.IsCompleted.ShouldBeFalse();
        sut.TryBeginOperation(MetricsActivity.Storage).ShouldBeNull();
        sut.TryBeginOperation(MetricsActivity.Collection).ShouldBeNull();
        operation.Dispose();
        using (await pending.WaitAsync(TimeSpan.FromSeconds(5))) sut.IsStorageEnabled.ShouldBeFalse();
        sut.IsStorageEnabled.ShouldBeTrue();
        sut.IsCollectionEnabled.ShouldBeTrue();
    }

    /// <summary>A cancelled wait releases its own pause without losing another owner's settings.</summary>
    /// <example><code>await tests.SuspendAsync_CancelledWait_ReleasesTemporaryPause();</code></example>
    [Fact]
    public async Task SuspendAsync_CancelledWait_ReleasesTemporaryPause()
    {
        var sut = new MetricsControl(new(), new());
        using var operation = sut.TryBeginOperation(MetricsActivity.Collection);
        using var cancellation = new CancellationTokenSource();
        var pending = sut.SuspendAsync(cancellationToken: cancellation.Token).AsTask();
        sut.Disable(MetricsActivity.Storage);
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await pending);
        sut.IsCollectionEnabled.ShouldBeTrue();
        sut.IsStorageEnabled.ShouldBeFalse();
        sut.GetState().CollectionSuspensions.ShouldBe(0);
    }

    /// <summary>Startup-disabled services remain available for runtime activation.</summary>
    /// <example><code>tests.Enable_StartupDisabled_ActivatesSharedService();</code></example>
    [Fact]
    public void Enable_StartupDisabled_ActivatesSharedService()
    {
        var services = new ServiceCollection();
        services.AddMetrics(o => o.Enabled(false).WithStorage(configure: storage => storage.Enabled(false)));
        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<IMetricsService>();
        sut.IsCollectionEnabled.ShouldBeFalse();
        sut.IsStorageEnabled.ShouldBeFalse();
        sut.Enable();
        host.GetRequiredService<IMetricsControl>().IsCollectionEnabled.ShouldBeTrue();
        host.GetRequiredService<IMetricsControl>().IsStorageEnabled.ShouldBeTrue();
    }

    /// <summary>Paused intervals remain identifiable after resume for truthful chart gaps.</summary>
    /// <example><code>tests.WasCollectionPaused_ResumedWindow_ReportsOverlap();</code></example>
    [Fact]
    public void WasCollectionPaused_ResumedWindow_ReportsOverlap()
    {
        var clock = new FakeTimeProvider();
        var start = clock.GetUtcNow();
        var sut = new MetricsControl(new(), new(), clock);
        clock.Advance(TimeSpan.FromSeconds(1));
        using (sut.Suspend(MetricsActivity.Collection)) clock.Advance(TimeSpan.FromSeconds(2));
        sut.CollectionElapsed.ShouldBe(TimeSpan.FromSeconds(1));
        sut.WasCollectionPaused(start, start.AddSeconds(1)).ShouldBeFalse();
        sut.WasCollectionPaused(start.AddSeconds(1), start.AddSeconds(2)).ShouldBeTrue();
        sut.WasCollectionPaused(start.AddSeconds(3), start.AddSeconds(4)).ShouldBeFalse();
    }

    /// <summary>Tracked work started during a pause cannot emit an unmatched decrement after resume.</summary>
    /// <example><code>tests.Track_PauseBoundaries_BalancesActiveWorkAndSkipsDuration();</code></example>
    [Fact]
    public void Track_PauseBoundaries_BalancesActiveWorkAndSkipsDuration()
    {
        var name = "bdk_test_control_" + Guid.NewGuid().ToString("N");
        long total = 0, current = 0; var durations = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) => { if (instrument.Name.StartsWith(name, StringComparison.Ordinal)) owner.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => { if (instrument.Name.EndsWith("_current", StringComparison.Ordinal)) current += value; else total += value; });
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => durations++);
        listener.Start();
        using var sut = new MetricsService();
        var before = sut.Track(name);
        var pause = sut.Suspend();
        before.Dispose();
        var ignored = sut.Track(name);
        sut.Increment(name);
        pause.Dispose();
        ignored.Dispose();
        total.ShouldBe(1); current.ShouldBe(0); durations.ShouldBe(0);
        using (sut.Track(name)) { }

        total.ShouldBe(2); current.ShouldBe(0); durations.ShouldBe(1);
    }

    /// <summary>Gauge registrations survive pauses without invoking application observers while disabled.</summary>
    /// <example><code>tests.RegisterObservableGauge_InitiallyPaused_ResumesObserver();</code></example>
    [Fact]
    public void RegisterObservableGauge_InitiallyPaused_ResumesObserver()
    {
        var name = "bdk_test_control_gauge_" + Guid.NewGuid().ToString("N");
        using var sut = new MetricsService();
        sut.Disable();
        var calls = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) => { if (instrument.Name == name) owner.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<double>((_, _, _, _) => { });
        listener.Start();
        using var registration = sut.RegisterObservableGauge(name, () => { calls++; return [new(42)]; });
        listener.RecordObservableInstruments(); calls.ShouldBe(0);
        sut.Enable();
        listener.RecordObservableInstruments(); calls.ShouldBe(1);
        sut.Disable();
        listener.RecordObservableInstruments(); calls.ShouldBe(1);
    }
}
