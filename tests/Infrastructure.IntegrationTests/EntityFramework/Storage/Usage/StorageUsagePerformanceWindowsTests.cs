// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

/// <summary>Verifies timing presets and measured operation counts used by usage performance qualification.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsagePerformanceWindowsTests</code></example>
public sealed class StorageUsagePerformanceWindowsTests
{
    /// <summary>Resolves explicit extended windows and defaults to the shorter user-authorized windows.</summary>
    /// <example><code>tests.FromProfile_KnownPreset_UsesActualDurations(null, 10, 30);</code></example>
    [Theory]
    [InlineData(null, 10, 30)]
    [InlineData("short", 10, 30)]
    [InlineData(" EXTENDED ", 30, 120)]
    public void FromProfile_KnownPreset_UsesActualDurations(string profile, int warmup, int measured)
    {
        var sut = StorageUsagePerformanceWindows.FromProfile(profile);

        sut.Warmup.ShouldBe(TimeSpan.FromSeconds(warmup));
        sut.Measured.ShouldBe(TimeSpan.FromSeconds(measured));
    }

    /// <summary>Rejects mistyped timing settings rather than silently using different measurement windows.</summary>
    /// <example><code>tests.FromProfile_UnknownPreset_RejectsConfiguration();</code></example>
    [Fact]
    public void FromProfile_UnknownPreset_RejectsConfiguration()
    {
        Should.Throw<ArgumentException>(() => StorageUsagePerformanceWindows.FromProfile("unknown"));
    }

    /// <summary>Uses the measured duration to preserve the same 1,000-operation minimum in both presets.</summary>
    /// <example><code>tests.HasEnoughOperations_SelectedDuration_PreservesMeasuredMinimum("short", 33, false);</code></example>
    [Theory]
    [InlineData("short", 33, false)]
    [InlineData("short", 34, true)]
    [InlineData("extended", 8, false)]
    [InlineData("extended", 9, true)]
    public void HasEnoughOperations_SelectedDuration_PreservesMeasuredMinimum(string profile, double rate, bool expected)
    {
        var sut = StorageUsagePerformanceWindows.FromProfile(profile);

        sut.HasEnoughOperations(rate).ShouldBe(expected);
    }

    /// <summary>Extends only explicitly selected datasets while recording the mixed profile honestly.</summary>
    /// <example><code>tests.ForStage_ExplicitException_PreservesOtherShortWindows(10000, true, "extended", 30, 120);</code></example>
    [Theory]
    [InlineData(10000, true, "extended", 30, 120)]
    [InlineData(10000, false, "short", 10, 30)]
    [InlineData(100000, true, "short", 10, 30)]
    public void ForStage_ExplicitException_PreservesOtherShortWindows(int count, bool heavy, string profile, int warmup, int measured)
    {
        var sut = StorageUsagePerformanceWindows.FromProfile("short", "10000:wide");

        var stage = sut.ForStage(count, heavy);

        sut.ProfileLabel.ShouldBe("mixed");
        stage.Profile.ShouldBe(profile);
        stage.Warmup.ShouldBe(TimeSpan.FromSeconds(warmup));
        stage.Measured.ShouldBe(TimeSpan.FromSeconds(measured));
    }

    /// <summary>Rejects unknown or duplicate stage exceptions rather than silently changing the measurement matrix.</summary>
    /// <example><code>tests.FromProfile_InvalidStageException_RejectsConfiguration("100:wide");</code></example>
    [Theory]
    [InlineData("100:wide")]
    [InlineData("10000:wide,10000:wide")]
    [InlineData("10000:unknown")]
    public void FromProfile_InvalidStageException_RejectsConfiguration(string stages)
    {
        Should.Throw<ArgumentException>(() => StorageUsagePerformanceWindows.FromProfile("short", stages));
    }
}
