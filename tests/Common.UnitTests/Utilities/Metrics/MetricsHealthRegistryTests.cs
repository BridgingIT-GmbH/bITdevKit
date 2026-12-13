// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using BridgingIT.DevKit.Tests.Metrics;

/// <summary>Uses deterministic control versions, owner changes, and overlapping callbacks.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsHealthRegistryTests</code></example>
public sealed class MetricsHealthRegistryTests
{
    /// <summary>Repeated baselines cannot defer a deadline. Unsupported siblings never become overdue.</summary>
    /// <example><code>tests.Snapshot_SummarizesIndependentPeriods();</code></example>
    [Fact]
    public void Snapshot_SummarizesIndependentPeriods()
    {
        var clock = new MetricsTestTimeProvider();
        var sut = new MetricsHealthRegistry(new MetricsControl(new(), new(), clock), new(), new(), clock);
        var rates = new MetricsGroupKey("system", "runtime");
        var http = new MetricsGroupKey("system", "http");
        sut.RegisterGroup(rates, TimeSpan.FromSeconds(1));
        sut.RegisterGroup(http, TimeSpan.FromSeconds(1));
        sut.RegisterGroup(new("database", "registration"), TimeSpan.Zero, unavailableReason: "unsupported");
        MetricsHealthState Summary() => MetricsHealthPolicy.SummarizeCollector(sut.Snapshot().Groups);
        Summary().ShouldBe(MetricsHealthState.WarmingUp);
        sut.CompleteAttempt(sut.BeginAttempt(rates), null, "busy");
        Summary().ShouldBe(MetricsHealthState.Degraded);
        sut.CompleteAttempt(sut.BeginAttempt(rates), null, baseline: true);
        Summary().ShouldBe(MetricsHealthState.Degraded);
        clock.Advance(TimeSpan.FromSeconds(3));
        sut.CompleteAttempt(sut.BeginAttempt(rates), null, baseline: true);
        Summary().ShouldBe(MetricsHealthState.Stale);
        sut.CompleteAttempt(sut.BeginAttempt(rates), clock.GetUtcNow());
        Summary().ShouldBe(MetricsHealthState.Degraded);
        sut.CompleteAttempt(sut.BeginAttempt(http), clock.GetUtcNow());
        Summary().ShouldBe(MetricsHealthState.Healthy);
        sut.Snapshot().Groups.Single(g => g.Key.Collector == "database").State.ShouldBe(MetricsHealthState.Unavailable);
    }

    /// <summary>Nested pause scopes start one new period and reject work that crossed the transition.</summary>
    /// <example><code>tests.Suspend_PreservesLastObservationUntilClear();</code></example>
    [Fact]
    public void Suspend_PreservesLastObservationUntilClear()
    {
        var clock = new MetricsTestTimeProvider();
        var control = new MetricsControl(new(), new(), clock);
        var sut = new MetricsHealthRegistry(control, new(), new(), clock);
        var key = new MetricsGroupKey("system", "runtime");
        sut.RegisterGroup(key, TimeSpan.FromSeconds(1));
        var sample = clock.GetUtcNow();
        sut.CompleteAttempt(sut.BeginAttempt(key), sample);
        var old = sut.BeginAttempt(key);
        using (control.Suspend(MetricsActivity.Storage))
        {
            sut.Snapshot().Groups.Single().State.ShouldBe(MetricsHealthState.Healthy);
            using (control.Suspend(MetricsActivity.Collection))
            {
                using (control.Suspend()) clock.Advance(TimeSpan.FromDays(1));
                sut.BeginAttempt(key).ShouldBeNull();
                sut.Snapshot().Groups.Single().State.ShouldBe(MetricsHealthState.Paused);
            }
        }

        sut.CompleteAttempt(old, clock.GetUtcNow());
        var group = sut.Snapshot().Groups.Single();
        group.State.ShouldBe(MetricsHealthState.WarmingUp);
        group.EligibleAtUtc.ShouldBe(clock.GetUtcNow());
        group.LastSuccessAtUtc.ShouldBe(sample);
        var late = sut.BeginAttempt(key);
        sut.Reset();
        sut.CompleteAttempt(late, clock.GetUtcNow());
        sut.Snapshot().Groups.Single().LastSuccessAtUtc.ShouldBeNull();
    }

    /// <summary>A replacement grant and a newer attempt each supersede earlier callbacks.</summary>
    /// <example><code>tests.Handoff_RejectsLateAndDuplicateReceipts();</code></example>
    [Fact]
    public void Handoff_RejectsLateAndDuplicateReceipts()
    {
        var clock = new MetricsTestTimeProvider();
        var sut = new MetricsHealthRegistry(new MetricsControl(new(), new(), clock), new(), new(), clock);
        var id = MetricsStorageIdentity.Hash("sample");
        var key = new MetricsGroupKey("database", "rates", id);
        var first = new MetricsResourceAuthority(id, 1, Guid.NewGuid(), 1, clock.GetTimestamp(), TimeSpan.FromMinutes(1), null);
        sut.RegisterGroup(key, TimeSpan.FromSeconds(1));
        sut.Snapshot().Groups.Single().State.ShouldBe(MetricsHealthState.Inactive);
        sut.SetAuthority(first);
        sut.CompleteAttempt(sut.BeginAttempt(key, first), clock.GetUtcNow());
        var old = sut.BeginAttempt(key, first);
        var next = first with { Token = Guid.NewGuid(), Fence = 2 };
        sut.SetAuthority(next);
        sut.CompleteAttempt(old, clock.GetUtcNow());
        sut.ResourceReport(first).ShouldBeNull();
        sut.ResourceReport(next).Groups.Single().LastSuccessAtUtc.ShouldBeNull();
        sut.ResourceReport(next).Groups.Single().State.ShouldBe(MetricsHealthState.WarmingUp);
        var earlier = sut.BeginAttempt(key, next);
        var current = sut.BeginAttempt(key, next);
        sut.CompleteAttempt(current, clock.GetUtcNow());
        sut.CompleteAttempt(current, null, "timeout");
        sut.CompleteAttempt(earlier, null, "busy");
        sut.ResourceReport(next).Groups.Single().State.ShouldBe(MetricsHealthState.Healthy);
        sut.Retire(id);
        sut.BeginAttempt(key, next).ShouldBeNull();
        sut.Retire(id, true);
        sut.Snapshot().Groups.ShouldBeEmpty();
    }
}
