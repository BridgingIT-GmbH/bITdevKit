// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.Benchmarks;

/// <summary>Measures allocations made by one first lookup in a fresh process.</summary>
/// <example><code>dotnet Common.Benchmarks.dll --enumeration-cold-allocation StringValue128</code></example>
public static class EnumerationColdAllocations
{
    /// <summary>Looks up the first member and returns the managed bytes allocated on the calling thread.</summary>
    /// <example><code>var bytes = EnumerationColdAllocations.Measure("StringValue128");</code></example>
    public static long Measure(string fixture) => fixture switch
    {
        nameof(StringValue4) => Measure<StringValue4, int, string>(1),
        nameof(StringValue128) => Measure<StringValue128, int, string>(1),
        nameof(DecimalValue4) => Measure<DecimalValue4, int, decimal>(1),
        nameof(DecimalValue128) => Measure<DecimalValue128, int, decimal>(1),
        nameof(StringId4) => Measure<StringId4, string, string>("id-001"),
        nameof(StringId128) => Measure<StringId128, string, string>("id-001"),
        _ => throw new ArgumentException("Unknown enumeration benchmark fixture.", nameof(fixture)),
    };

    private static long Measure<TEnumeration, TId, TValue>(TId id)
        where TEnumeration : class, IEnumeration<TId, TValue>
        where TId : IComparable
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = Enumeration<TId, TValue>.FromId<TEnumeration>(id);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        if (!ReferenceEquals(result, typeof(TEnumeration).GetField("Member001")!.GetValue(null)))
        {
            throw new InvalidOperationException("The first lookup did not return the declared member.");
        }

        return allocated;
    }
}
