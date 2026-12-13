// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Caching;

using System.Diagnostics.Metrics;
using BridgingIT.DevKit.Application.Caching;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies canonical names on cache instruments created outside the shared metrics service.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CacheMetricNamingTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class CacheMetricNamingTests
{
    /// <summary>Publishes canonical cache fact and operation instruments without shared metrics registration.</summary>
    /// <example><code>await suite.CacheOperations_WithoutSharedMetrics_UseCanonicalInstrumentNames();</code></example>
    [Fact]
    public async Task CacheOperations_WithoutSharedMetrics_UseCanonicalInstrumentNames()
    {
        var names = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name != CacheMetrics.InstrumentationName) return;

            names.Add(instrument.Name);
            owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => { });
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => { });
        listener.Start();
        var services = new ServiceCollection();
        services.AddApplicationCaching().WithMetrics().WithValueContract<string>("text").WithCollection<string>("items");
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IApplicationCache>().GetCollection<string>("items");

        var result = await sut.GetOrLoadAsync(new("key"), (_, _) => ValueTask.FromResult(Result<CacheLoadResult<string>>.Success(new("value"))));

        result.IsSuccess.ShouldBeTrue();
        names.ShouldContain("bdk_caching_operations");
        names.ShouldContain("bdk_caching_operation_duration");
        names.ShouldContain("bdk_caching_fact_request");
        names.ShouldAllBe(name => name.StartsWith("bdk_caching_", StringComparison.Ordinal) && !name.Contains('.'));
    }
}
