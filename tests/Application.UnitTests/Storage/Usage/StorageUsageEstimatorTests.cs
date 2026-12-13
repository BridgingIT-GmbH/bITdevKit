// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage.Usage;

using BridgingIT.DevKit.Application.Storage;

/// <summary>Verifies sample estimates and explicit unknown measurements.</summary>
/// <example><code>var sut = StorageUsageEstimator.Estimate(capture, options);</code></example>
public class StorageUsageEstimatorTests
{
    private static readonly DateTimeOffset CapturedAt = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Checks byte-weighted compression with unequal record sizes and scope shares.</summary>
    /// <example><code>Estimate_CompleteSample_UsesWeightedByteTotals();</code></example>
    [Fact]
    public void Estimate_CompleteSample_UsesWeightedByteTotals()
    {
        var samples = Enumerable.Range(0, 8).Select(_ => new StorageUsageSample { Scope = "invoices", OriginalBytes = 100, StoredBytes = 50 })
            .Concat(Enumerable.Range(0, 8).Select(_ => new StorageUsageSample { Scope = "reports", OriginalBytes = 900, StoredBytes = 90 })).ToArray();
        var sut = StorageUsageEstimator.Estimate(Create(samples), new());
        sut.Totals.ItemCount.Value.ShouldBe(1000);
        sut.Totals.OriginalBytes.Value.ShouldBe(500000);
        sut.Totals.StoredBytes.Value.ShouldBe(70000);
        sut.Totals.CompressionRatio.ShouldBe(0.14);
        sut.Scopes.Single(scope => scope.Scope == "invoices").ItemCount.Value.ShouldBe(500);
        sut.State.ShouldBe(StorageUsageState.Available);
    }

    /// <summary>Retains catalog totals when a scope has too few observations.</summary>
    /// <example><code>Estimate_InsufficientCoverage_ReportsUnknownNotZero();</code></example>
    [Fact]
    public void Estimate_InsufficientCoverage_ReportsUnknownNotZero()
    {
        var sut = StorageUsageEstimator.Estimate(Create([new() { Scope = "rare", OriginalBytes = 100, StoredBytes = 50 }]), new());
        sut.Totals.ItemCount.Value.ShouldBe(1000);
        sut.Scopes.Single().ItemCount.Value.ShouldBeNull();
        sut.Totals.OriginalBytes.Value.ShouldBeNull();
        sut.IsPartial.ShouldBeTrue();
    }

    /// <summary>Discards truncated samples without extrapolating their first rows.</summary>
    /// <example><code>Estimate_TruncatedSample_DoesNotEstimate();</code></example>
    [Fact]
    public void Estimate_TruncatedSample_DoesNotEstimate()
    {
        var capture = Create(Enumerable.Repeat(new StorageUsageSample { Scope = "invoices", OriginalBytes = 100, StoredBytes = 40 }, 8).ToArray()) with { SampleComplete = false };
        var sut = StorageUsageEstimator.Estimate(capture, new());
        sut.Totals.StoredBytes.Value.ShouldBeNull();
        sut.SampledRecords.ShouldBe(0);
    }

    /// <summary>Allows compression expansion and avoids division by zero.</summary>
    /// <example><code>Ratio_ExpansionAndZero_AreRepresentedTruthfully();</code></example>
    [Fact]
    public void Ratio_ExpansionAndZero_AreRepresentedTruthfully()
    {
        var samples = Enumerable.Repeat(new StorageUsageSample { Scope = "empty", OriginalBytes = 0, StoredBytes = 20 }, 8).ToArray();
        var sut = StorageUsageEstimator.Estimate(Create(samples), new());
        sut.Totals.CompressionRatio.ShouldBeNull();
        sut.Totals.BytesSaved.ShouldBe(-20000);
    }

    /// <summary>Copies supplied lists so external mutation cannot change a capture.</summary>
    /// <example><code>Capture_CallerMutation_DoesNotChangeMetadata();</code></example>
    [Fact]
    public void Capture_CallerMutation_DoesNotChangeMetadata()
    {
        var samples = new[] { new StorageUsageSample { Scope = "invoices", OriginalBytes = 1, StoredBytes = 1 } };
        var sut = Create(samples);
        samples[0] = new() { Scope = "modified" };
        sut.Sample[0].Scope.ShouldBe("invoices");
        Should.Throw<ArgumentOutOfRangeException>(() => new StorageUsageObservation { Value = double.NaN });
    }

    private static StorageUsageCapture Create(IReadOnlyList<StorageUsageSample> samples) => new()
    {
        Descriptor = new() { Feature = StorageUsageFeature.Blobs, PhysicalStoreKey = "test", DatabaseKey = "database" },
        StartedAt = CapturedAt,
        CompletedAt = CapturedAt,
        ItemCount = new() { Value = 1000, CapturedAt = CapturedAt, Quality = StorageUsageQuality.Estimated },
        Sample = samples,
        SampleComplete = true,
        State = StorageUsageState.Partial
    };
}
