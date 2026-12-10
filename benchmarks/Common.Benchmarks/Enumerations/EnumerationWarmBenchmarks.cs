// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.Benchmarks;

using System.Text.Json;
using BenchmarkDotNet.Attributes;

/// <summary>Measures discovery, successful lookup, and scalar JSON round trips after first use.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Common.Benchmarks -- --filter *EnumerationWarmBenchmarks*</code></example>
[MemoryDiagnoser]
[GenericTypeArguments(typeof(StringValue4), typeof(int), typeof(string))]
[GenericTypeArguments(typeof(StringValue128), typeof(int), typeof(string))]
[GenericTypeArguments(typeof(DecimalValue4), typeof(int), typeof(decimal))]
[GenericTypeArguments(typeof(DecimalValue128), typeof(int), typeof(decimal))]
[GenericTypeArguments(typeof(StringId4), typeof(string), typeof(string))]
[GenericTypeArguments(typeof(StringId128), typeof(string), typeof(string))]
public class EnumerationWarmBenchmarks<TEnumeration, TId, TValue>
    where TEnumeration : class, IEnumeration<TId, TValue>
    where TId : IComparable
    where TValue : IComparable
{
    private TEnumeration first = null!;
    private TEnumeration last = null!;
    private Func<TValue, TEnumeration> fromValue = null!;
    private JsonSerializerOptions options = null!;

    /// <summary>Prepares known member references and verifies every measured operation.</summary>
    /// <example><code>benchmark.Setup();</code></example>
    [GlobalSetup]
    public void Setup()
    {
        var type = typeof(TEnumeration);
        var enumerationBase = type.BaseType!;
        var count = type.Name.EndsWith("128", StringComparison.Ordinal) ? 128 : 4;
        this.first = (TEnumeration)type.GetField("Member001")!.GetValue(null)!;
        this.last = (TEnumeration)type.GetField($"Member{count:000}")!.GetValue(null)!;
        this.fromValue = enumerationBase.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
            .Single(method => method.Name == "FromValue")
            .MakeGenericMethod(type)
            .CreateDelegate<Func<TValue, TEnumeration>>();
        this.options = new JsonSerializerOptions();
        this.options.Converters.Add(new EnumerationJsonConverter<TEnumeration, TId, TValue>());

        var declared = Enumerable.Range(1, count).Select(index => type.GetField($"Member{index:000}")!.GetValue(null));
        var discovered = Enumeration<TId, TValue>.GetAll<TEnumeration>().ToArray();
        if (this.GetAll() != count || discovered.Length != count ||
            !discovered.Zip(declared, ReferenceEquals).All(matches => matches) ||
            !ReferenceEquals(this.FromFirstId(), this.first) ||
            !ReferenceEquals(this.FromLastId(), this.last) || !ReferenceEquals(this.FromFirstValue(), this.first) ||
            !ReferenceEquals(this.FromLastValue(), this.last) || !ReferenceEquals(this.JsonRoundTrip(), this.last))
        {
            throw new InvalidOperationException("Enumeration benchmark fixture did not resolve its declared members.");
        }
    }

    /// <summary>Traverses and counts every declared member.</summary>
    /// <example><code>var count = benchmark.GetAll();</code></example>
    [Benchmark]
    public int GetAll()
    {
        var count = 0;
        foreach (var member in Enumeration<TId, TValue>.GetAll<TEnumeration>())
        {
            if (member is null)
            {
                throw new InvalidOperationException("An unexpected null member was discovered.");
            }

            count++;
        }

        return count;
    }

    /// <summary>Looks up the first member by identifier.</summary>
    /// <example><code>var member = benchmark.FromFirstId();</code></example>
    [Benchmark]
    public TEnumeration FromFirstId() => Enumeration<TId, TValue>.FromId<TEnumeration>(this.first.Id);

    /// <summary>Looks up the last member by identifier.</summary>
    /// <example><code>var member = benchmark.FromLastId();</code></example>
    [Benchmark]
    public TEnumeration FromLastId() => Enumeration<TId, TValue>.FromId<TEnumeration>(this.last.Id);

    /// <summary>Looks up the first member by value through the fixture's base type.</summary>
    /// <example><code>var member = benchmark.FromFirstValue();</code></example>
    [Benchmark]
    public TEnumeration FromFirstValue() => this.fromValue(this.first.Value);

    /// <summary>Looks up the last member by value through the fixture's base type.</summary>
    /// <example><code>var member = benchmark.FromLastValue();</code></example>
    [Benchmark]
    public TEnumeration FromLastValue() => this.fromValue(this.last.Value);

    /// <summary>Serializes and restores the last member by its scalar ID.</summary>
    /// <example><code>var member = benchmark.JsonRoundTrip();</code></example>
    [Benchmark]
    public TEnumeration JsonRoundTrip() => JsonSerializer.Deserialize<TEnumeration>(
        JsonSerializer.SerializeToUtf8Bytes(this.last, this.options), this.options)!;
}
