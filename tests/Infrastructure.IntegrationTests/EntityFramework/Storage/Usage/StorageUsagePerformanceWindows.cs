// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

/// <summary>Defines test-only foreground windows without changing collection cadence or qualification gates.</summary>
/// <param name="Profile">The short or extended window preset recorded in proof artifacts.</param>
/// <param name="Warmup">The unmeasured warmup before each foreground window.</param>
/// <param name="Measured">The duration used for latency samples and operation-count qualification.</param>
/// <example><code>var windows = StorageUsagePerformanceWindows.FromEnvironment();</code></example>
public sealed record StorageUsagePerformanceWindows(string Profile, TimeSpan Warmup, TimeSpan Measured)
{
    private static readonly string[] KnownStages = ["10000:normal", "100000:normal", "1000000:normal", "10000:wide", "100000:wide", "1000000:wide"];

    /// <summary>Gets the explicitly selected stages that use extended windows instead of the default preset.</summary>
    /// <example><code>var extended = windows.ExtendedStages;</code></example>
    public IReadOnlyList<string> ExtendedStages { get; init; } = [];

    /// <summary>Gets the artifact label, including mixed when selected stages extend a short default.</summary>
    /// <example><code>var label = windows.ProfileLabel;</code></example>
    public string ProfileLabel => this.Profile == "short" && this.ExtendedStages.Count > 0 ? "mixed" : this.Profile;

    /// <summary>Reads short windows by default or extended windows from BDK_STORAGE_USAGE_WINDOWS.</summary>
    /// <example><code>BDK_STORAGE_USAGE_WINDOWS=extended dotnet test --filter Category=StorageUsageScale</code></example>
    public static StorageUsagePerformanceWindows FromEnvironment() => FromProfile(Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_WINDOWS"), Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_EXTENDED_STAGES"));

    /// <summary>Resolves the 10/30-second short preset or the 30/120-second extended preset and rejects unknown values.</summary>
    /// <example><code>var windows = StorageUsagePerformanceWindows.FromProfile("extended");</code></example>
    public static StorageUsagePerformanceWindows FromProfile(string profile, string extendedStages = null)
    {
        var windows = profile?.Trim().ToLowerInvariant() switch
        {
            null or "" or "short" => new StorageUsagePerformanceWindows("short", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)),
            "extended" => new StorageUsagePerformanceWindows("extended", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)),
            _ => throw new ArgumentException("BDK_STORAGE_USAGE_WINDOWS must be short or extended.", nameof(profile))
        };
        if (extendedStages?.Length > 256) throw new ArgumentException("Extended stage selection exceeds its bounds.", nameof(extendedStages));
        var selected = (extendedStages ?? string.Empty).ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (selected.Length > KnownStages.Length || selected.Distinct(StringComparer.Ordinal).Count() != selected.Length || selected.Any(stage => !KnownStages.Contains(stage)))
            throw new ArgumentException("BDK_STORAGE_USAGE_EXTENDED_STAGES must contain distinct known dataset stages, such as 10000:wide.", nameof(extendedStages));
        return windows with { ExtendedStages = Array.AsReadOnly(selected) };
    }

    /// <summary>Resolves the explicitly extended or default windows for one actual dataset.</summary>
    /// <example><code>var stage = windows.ForStage(10000, heavy: true);</code></example>
    public StorageUsagePerformanceWindows ForStage(int count, bool heavy) => this.ExtendedStages.Contains(count + ":" + (heavy ? "wide" : "normal")) ? FromProfile("extended") : this;

    /// <summary>Requires at least 1,000 actual measured operations at the selected window duration.</summary>
    /// <example><code>var enough = windows.HasEnoughOperations(operationsPerSecond);</code></example>
    public bool HasEnoughOperations(double operationsPerSecond) => operationsPerSecond * this.Measured.TotalSeconds >= 1000;
}
