// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

/// <summary>Protects owner-specific export cursors while owner instances are reused, copied, and retired.</summary>
/// <example><code>tests.Reset_AcknowledgedOwners_RestoresCaptureEligibility();</code></example>
public sealed class MetricsStorageSourceTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Acknowledges matching streams independently for distinct process or resource owners.</summary>
    /// <example><code>tests.Capture_DistinctOwners_KeepsAcknowledgementsIndependent(MetricsOwnershipKind.SharedResource);</code></example>
    [Theory]
    [InlineData(MetricsOwnershipKind.NodeRun)]
    [InlineData(MetricsOwnershipKind.SharedResource)]
    public void Capture_DistinctOwners_KeepsAcknowledgementsIndependent(MetricsOwnershipKind kind)
    {
        // Arrange
        var first = Observation(Owner(kind, "first"));
        var second = Observation(kind == MetricsOwnershipKind.NodeRun ? first.Owner with { RunId = Guid.NewGuid() } : Owner(kind, "second"));
        var sut = Source(() => [first, second]);

        // Act
        sut.CompleteCapture([first]);
        var captured = sut.Capture(ObservedAt);

        // Assert
        captured.Count.ShouldBe(1);
        captured[0].ShouldBeSameAs(second);
        sut.GetHistoryWatermark(first.StreamKey, first.Owner).ShouldBe(ObservedAt);
        sut.GetHistoryWatermark(second.StreamKey, second.Owner).ShouldBeNull();
        sut.CompleteCapture(captured);
        sut.Capture(ObservedAt).ShouldBeEmpty();
    }

    /// <summary>Recognizes changed identities on owner copies and shares cursors with equal copies.</summary>
    /// <example><code>tests.Capture_OwnerWithCopy_UsesItsCompleteIdentity(MetricsOwnershipKind.NodeRun);</code></example>
    [Theory]
    [InlineData(MetricsOwnershipKind.NodeRun)]
    [InlineData(MetricsOwnershipKind.SharedResource)]
    public void Capture_OwnerWithCopy_UsesItsCompleteIdentity(MetricsOwnershipKind kind)
    {
        // Arrange
        var owner = Owner(kind, "first");
        var point = Observation(owner);
        IReadOnlyList<MetricsStorageObservation> current = [point];
        var sut = Source(() => current);
        sut.CompleteCapture(sut.Capture(ObservedAt));
        var successor = kind == MetricsOwnershipKind.SharedResource
            ? owner with { ResourceId = MetricsStorageIdentity.Hash("second") }
            : owner with { NodeId = "second" };

        // Act
        current = [point with { Owner = successor }];
        var captured = sut.Capture(ObservedAt);

        // Assert
        captured.Count.ShouldBe(1);
        captured[0].ShouldBeSameAs(current[0]);
        sut.GetHistoryWatermark(point.StreamKey, owner).ShouldBe(ObservedAt);
        sut.GetHistoryWatermark(point.StreamKey, successor).ShouldBeNull();
        sut.CompleteCapture(captured);
        current = [point with { Owner = successor with { } }];
        sut.GetHistoryWatermark(point.StreamKey, current[0].Owner).ShouldBe(ObservedAt);
        sut.Capture(ObservedAt).ShouldBeEmpty();
    }

    /// <summary>Preserves the default process cursor independently from an explicitly identified owner.</summary>
    /// <example><code>tests.Capture_NullOwner_RemainsIndependentOfExplicitOwner();</code></example>
    [Fact]
    public void Capture_NullOwner_RemainsIndependentOfExplicitOwner()
    {
        // Arrange
        var implicitOwner = Observation(null);
        var explicitOwner = Observation(Owner(MetricsOwnershipKind.NodeRun, "first"));
        var sut = Source(() => [implicitOwner, explicitOwner]);

        // Act
        sut.CompleteCapture([implicitOwner]);
        var captured = sut.Capture(ObservedAt);

        // Assert
        sut.GetHistoryWatermark(implicitOwner.StreamKey).ShouldBe(ObservedAt);
        sut.GetHistoryWatermark(explicitOwner.StreamKey, explicitOwner.Owner).ShouldBeNull();
        captured.Count.ShouldBe(1);
        captured[0].ShouldBeSameAs(explicitOwner);
        sut.CompleteCapture(captured);
        sut.Capture(ObservedAt).ShouldBeEmpty();
    }

    /// <summary>Reuses one owner across payload and history changes without replacing observation headers.</summary>
    /// <example><code>tests.Capture_ReusedOwner_FiltersCheckpointPayloadAndHistoryTime();</code></example>
    [Fact]
    public void Capture_ReusedOwner_FiltersCheckpointPayloadAndHistoryTime()
    {
        // Arrange
        var owner = Owner(MetricsOwnershipKind.SharedResource, "first");
        var history = Observation(owner);
        var checkpoint = history with { Kind = MetricsStorageRecordKind.Checkpoint };
        IReadOnlyList<MetricsStorageObservation> current = [checkpoint, history];
        var sut = Source(() => current);
        sut.CompleteCapture(sut.Capture(ObservedAt));
        var next = ObservedAt.AddSeconds(1);
        current = [checkpoint with { ObservedAtUtc = next }, history];
        sut.Capture(next).ShouldBeEmpty();

        // Act
        current = [checkpoint with { PayloadJson = "{\"Value\":2}", ObservedAtUtc = next, ResourceLeaseToken = Guid.NewGuid(), ResourceLeaseFence = 2 }, history with { ObservedAtUtc = next }];
        var captured = sut.Capture(next);
        var repeated = sut.Capture(next);

        // Assert
        captured.Count.ShouldBe(2);
        captured[0].ShouldBeSameAs(current[0]);
        captured[1].ShouldBeSameAs(current[1]);
        repeated[0].ShouldBeSameAs(current[0]);
        repeated[1].ShouldBeSameAs(current[1]);
        sut.GetHistoryWatermark(history.StreamKey, owner).ShouldBe(ObservedAt);
        sut.CompleteCapture(captured);
        sut.GetHistoryWatermark(history.StreamKey, owner).ShouldBe(next);
        sut.Capture(next).ShouldBeEmpty();
    }

    /// <summary>Discards both cursor kinds only for owner streams excluded from the retained set.</summary>
    /// <example><code>tests.RetainStreams_EvictedOwnerStream_DropsOnlyItsCursors();</code></example>
    [Fact]
    public void RetainStreams_EvictedOwnerStream_DropsOnlyItsCursors()
    {
        // Arrange
        var owner = Owner(MetricsOwnershipKind.SharedResource, "first");
        var retained = Observation(owner);
        var otherOwner = Observation(Owner(MetricsOwnershipKind.SharedResource, "second"));
        var otherStream = Observation(owner, "other");
        MetricsStorageObservation[] observations = [retained, retained with { Kind = MetricsStorageRecordKind.Checkpoint }, otherOwner, otherOwner with { Kind = MetricsStorageRecordKind.Checkpoint }, otherStream, otherStream with { Kind = MetricsStorageRecordKind.Checkpoint }];
        var sut = Source(() => observations);
        sut.CompleteCapture(observations);

        // Act
        sut.RetainStreams(new HashSet<(string Owner, string Stream)> { (owner.Key, retained.StreamKey) });
        var captured = sut.Capture(ObservedAt);

        // Assert
        sut.GetHistoryWatermark(retained.StreamKey, owner).ShouldBe(ObservedAt);
        sut.GetHistoryWatermark(otherOwner.StreamKey, otherOwner.Owner).ShouldBeNull();
        sut.GetHistoryWatermark(otherStream.StreamKey, owner).ShouldBeNull();
        captured.ShouldBe(observations.Skip(2).ToArray());
        sut.CompleteCapture(captured);
        sut.Capture(ObservedAt).ShouldBeEmpty();
    }

    /// <summary>Clears explicit and implicit owner cursors while invoking the source reset callback.</summary>
    /// <example><code>tests.Reset_AcknowledgedOwners_RestoresCaptureEligibility();</code></example>
    [Fact]
    public void Reset_AcknowledgedOwners_RestoresCaptureEligibility()
    {
        // Arrange
        var owned = Observation(Owner(MetricsOwnershipKind.SharedResource, "first"));
        var unowned = Observation(null);
        MetricsStorageObservation[] observations = [owned, owned with { Kind = MetricsStorageRecordKind.Checkpoint }, unowned];
        var resets = 0;
        var sut = Source(() => observations, () => resets++);
        sut.CompleteCapture(observations);
        sut.Capture(ObservedAt).ShouldBeEmpty();

        // Act
        sut.Reset();

        // Assert
        resets.ShouldBe(1);
        sut.GetHistoryWatermark(owned.StreamKey, owned.Owner).ShouldBeNull();
        sut.GetHistoryWatermark(unowned.StreamKey).ShouldBeNull();
        sut.Capture(ObservedAt).ShouldBe(observations);
        sut.CompleteCapture(observations);
        sut.Capture(ObservedAt).ShouldBeEmpty();
    }

    private static MetricsStorageSource Source(Func<IReadOnlyList<MetricsStorageObservation>> capture, Action reset = null) =>
        new("test_source", _ => capture(), _ => { }, reset ?? (() => { }));

    private static MetricsOwner Owner(MetricsOwnershipKind kind, string name) => kind == MetricsOwnershipKind.SharedResource
        ? MetricsOwner.ForResource(MetricsStorageIdentity.Hash(name))
        : new(kind, name, Guid.NewGuid(), string.Empty);

    private static MetricsStorageObservation Observation(MetricsOwner owner, string stream = "values") =>
        MetricsStorageObservation.Create("test_source", stream, "test", ObservedAt, new { Value = 1 }) with
        {
            Owner = owner,
            ResourceLeaseToken = owner?.Kind == MetricsOwnershipKind.SharedResource ? Guid.NewGuid() : Guid.Empty,
            ResourceLeaseFence = owner?.Kind == MetricsOwnershipKind.SharedResource ? 1 : 0
        };
}
