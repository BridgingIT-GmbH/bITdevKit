// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using BridgingIT.DevKit.Tests.Metrics;

/// <summary>Qualifies actual retained memory records independently of the routine unit suite.</summary>
/// <example><code>BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=memory dotnet test --filter Category=MetricsStorageScale</code></example>
[Collection("MetricsStorageScale")]
public sealed class MetricsStorageMemoryScaleTests
{
    /// <summary>Measures indexed reads, writes, expiration, and clear at five million retained records.</summary>
    /// <example><code>await tests.StandardProfile();</code></example>
    [MetricsStorageScaleFact("memory")]
    [Trait("Category", "MetricsStorageScale")]
    public Task StandardProfile() => RunAsync(false);

    /// <summary>Checks byte bounds with 100,000 wide observations.</summary>
    /// <example><code>await tests.WideProfile();</code></example>
    [MetricsStorageScaleFact("memory")]
    [Trait("Category", "MetricsStorageScale")]
    public Task WideProfile() => RunAsync(true);

    /// <summary>Replays a full week of one-second samples against a bounded memory store.</summary>
    /// <example><code>await tests.IncidentWeekScale();</code></example>
    [MetricsStorageScaleFact("memory")]
    public Task IncidentWeekScale()
    {
        var clock = new MetricsTestTimeProvider();
        return MetricsStorageScaleFixture.SeedInvestigationAsync(new InMemoryMetricsStorageProvider(new MetricsStorageOptions(), clock), clock, "memory");
    }

    private static async Task RunAsync(bool wide)
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions { MemoryMaximumRecords = 5100000, MemoryMaximumBytes = 34359738368 };

        var store = new InMemoryMetricsStorageProvider(options, clock);
        await MetricsStorageScaleFixture.RunAsync(store, clock, "memory", async (state, stream, token) =>
        {
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var first = await store.ReadHistoryAsync(new(state.Generation, stream, now, 32), token);
            first.IsSuccess.ShouldBeTrue(); store.LastQueryCandidateVisits.ShouldBeLessThanOrEqualTo(33);
            var firstVisits = store.LastQueryCandidateVisits;
            if (first.Value.HasMore)
            {
                var next = await store.ReadHistoryAsync(new(state.Generation, stream, now, 32, first.Value.Cursor), token);
                next.IsSuccess.ShouldBeTrue(); store.LastQueryCandidateVisits.ShouldBeLessThanOrEqualTo(33);
            }

            return new { Access = "exact per-stream ordered index", FirstCandidateVisits = firstVisits, CursorCandidateVisits = store.LastQueryCandidateVisits, RetainedRecords = store.RetainedRecordCount, AccountedBytes = store.AccountedRetainedBytes };
        }, wide);
    }
}
