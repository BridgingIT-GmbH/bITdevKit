// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage.Usage;

using BridgingIT.DevKit.Application.Storage;

/// <summary>Verifies unavailable values and observation consistency.</summary>
/// <example><code>var sut = new StorageUsagePhysicalSize();</code></example>
public class StorageUsageContractTests
{
    /// <summary>Keeps a partial physical subtotal separate from the unknown total.</summary>
    /// <example><code>PhysicalSize_MissingDimensions_DoesNotClaimCompleteTotal();</code></example>
    [Fact]
    public void PhysicalSize_MissingDimensions_DoesNotClaimCompleteTotal()
    {
        var sut = new StorageUsagePhysicalSize { DataBytes = 8192 };
        sut.TotalBytes.ShouldBeNull();
        sut.AvailableSubtotal.ShouldBe(8192);
    }

    /// <summary>Does not combine byte measurements taken at different times into a ratio.</summary>
    /// <example><code>Ratio_DifferentCaptureTimes_IsUnknown();</code></example>
    [Fact]
    public void Ratio_DifferentCaptureTimes_IsUnknown()
    {
        var capturedAt = DateTimeOffset.UtcNow;
        var sut = new StorageUsageScopeSnapshot
        {
            OriginalBytes = new() { Value = 100, CapturedAt = capturedAt },
            StoredBytes = new() { Value = 40, CapturedAt = capturedAt.AddMinutes(-5), IsStale = true }
        };
        sut.CompressionRatio.ShouldBeNull();
        sut.BytesSaved.ShouldBeNull();
    }

    /// <summary>Rejects invalid numeric observations rather than leaking invalid JSON.</summary>
    /// <example><code>Observation_InvalidValue_IsRejected(-1);</code></example>
    [Theory]
    [InlineData(-1)]
    [InlineData(double.PositiveInfinity)]
    public void Observation_InvalidValue_IsRejected(double value)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new StorageUsageObservation { Value = value });
        StorageUsageObservation.Unknown.Value.ShouldBeNull();
    }
}
