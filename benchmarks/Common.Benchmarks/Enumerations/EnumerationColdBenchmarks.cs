// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.Benchmarks;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;

/// <summary>Measures the first ID lookup in a fresh benchmark process.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Common.Benchmarks -- --filter *EnumerationColdBenchmarks*</code></example>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.ColdStart, launchCount: 10, warmupCount: 0, iterationCount: 1, invocationCount: 1)]
[GenericTypeArguments(typeof(StringValue4), typeof(int), typeof(string))]
[GenericTypeArguments(typeof(StringValue128), typeof(int), typeof(string))]
[GenericTypeArguments(typeof(DecimalValue4), typeof(int), typeof(decimal))]
[GenericTypeArguments(typeof(DecimalValue128), typeof(int), typeof(decimal))]
[GenericTypeArguments(typeof(StringId4), typeof(string), typeof(string))]
[GenericTypeArguments(typeof(StringId128), typeof(string), typeof(string))]
public class EnumerationColdBenchmarks<TEnumeration, TId, TValue>
    where TEnumeration : class, IEnumeration<TId, TValue>
    where TId : IComparable
{
    private readonly TId firstId = typeof(TId) == typeof(int) ? (TId)(object)1 : (TId)(object)"id-001";
    private TEnumeration result = null!;

    /// <summary>Resolves the first member without touching the fixture type in setup.</summary>
    /// <example><code>var member = benchmark.FirstLookup();</code></example>
    [Benchmark]
    public TEnumeration FirstLookup() => this.result = Enumeration<TId, TValue>.FromId<TEnumeration>(this.firstId);

    /// <summary>Confirms member identity after timing so the first lookup stays cold.</summary>
    /// <example><code>benchmark.ValidateResult();</code></example>
    [GlobalCleanup]
    public void ValidateResult()
    {
        var declared = typeof(TEnumeration).GetField("Member001")!.GetValue(null);
        if (!ReferenceEquals(this.result, declared))
        {
            throw new InvalidOperationException("The first lookup did not return the declared member.");
        }
    }
}
