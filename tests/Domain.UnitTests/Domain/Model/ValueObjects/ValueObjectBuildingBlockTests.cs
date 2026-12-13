// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using BridgingIT.DevKit.Domain.Model;

/// <summary>Verifies ordering, sequence equality, and range boundaries for value objects.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ValueObjectBuildingBlockTests</code></example>
public class ValueObjectBuildingBlockTests
{
    /// <summary>Checks that string ordering is ordinal and agrees with scalar equality.</summary>
    /// <example><code>var comparison = new ComparableText("A").CompareTo(new ComparableText("a"));</code></example>
    [Fact]
    public void ComparableScalar_OrdersStringsOrdinallyAndHandlesNull()
    {
        var sut = new ComparableText("A");
        var equal = new ComparableText("A");
        var higher = new ComparableText("a");

        ComparableText[] unsorted = [higher, null, sut];
        unsorted.Order().ShouldBe([null, sut, higher]);
        sut.CompareTo(equal).ShouldBe(0);
        sut.Equals(equal).ShouldBeTrue();
        sut.Equals(higher).ShouldBeFalse();
        sut.CompareTo(null).ShouldBePositive();
        Should.Throw<ArgumentException>(() => ((IComparable)sut).CompareTo("A"));
        (sut < higher).ShouldBeTrue();
        (higher > sut).ShouldBeTrue();
        (sut <= equal).ShouldBeTrue();
        (sut >= equal).ShouldBeTrue();
        (sut < null).ShouldBeFalse();
        (null < sut).ShouldBeTrue();
    }

    /// <summary>Checks that list creation rejects missing or empty sequences.</summary>
    /// <example><code>NonEmptyList&lt;int&gt;.Create([]).IsFailure</code></example>
    [Fact]
    public void NonEmptyList_RejectsMissingAndEmptyInput()
    {
        NonEmptyList<int>.Create(null).IsFailure.ShouldBeTrue();
        NonEmptyList<int>.Create([]).IsFailure.ShouldBeTrue();
    }

    /// <summary>Checks that a list snapshots its input and compares elements in order.</summary>
    /// <example><code>var list = NonEmptyList&lt;int&gt;.Create([3, 1, 3]).Value;</code></example>
    [Fact]
    public void NonEmptyList_PreservesOrderAndDuplicatesInItsSnapshot()
    {
        int[] source = [3, 1, 3];
        var sut = NonEmptyList<int>.Create(source).Value;
        var equal = NonEmptyList<int>.Create([3, 1, 3]).Value;
        var reordered = NonEmptyList<int>.Create([3, 3, 1]).Value;
        source[0] = 9;

        sut.Count.ShouldBe(3);
        sut[0].ShouldBe(3);
        sut.ToArray().ShouldBe([3, 1, 3]);
        sut.Equals(equal).ShouldBeTrue();
        sut.GetHashCode().ShouldBe(equal.GetHashCode());
        sut.Equals(reordered).ShouldBeFalse();
        sut.Equals(NonEmptyList<int>.Create([3, 1]).Value).ShouldBeFalse();
    }

    /// <summary>Checks that repeated pairs spread across hash buckets instead of cancelling each other.</summary>
    /// <example><code>var list = NonEmptyList&lt;int&gt;.Create([2, 2]).Value;</code></example>
    [Fact]
    public void NonEmptyList_GetHashCode_RepeatedPairsHaveVariedHashes()
    {
        var sut = Enumerable.Range(1, 2000)
            .Select(value => NonEmptyList<int>.Create([value, value]).Value)
            .ToArray();

        sut.Select(value => value.GetHashCode()).Distinct().Count().ShouldBeGreaterThan(1900);
        sut.ToHashSet().Count.ShouldBe(sut.Length);
    }

    /// <summary>Checks that list order contributes to hashing and equal lists keep equal hashes.</summary>
    /// <example><code>var list = NonEmptyList&lt;int&gt;.Create([1, 2, 3]).Value;</code></example>
    [Fact]
    public void NonEmptyList_GetHashCode_AccountsForElementOrder()
    {
        NonEmptyList<int>[] sut =
        [
            NonEmptyList<int>.Create([1, 2, 3]).Value,
            NonEmptyList<int>.Create([2, 1, 3]).Value,
            NonEmptyList<int>.Create([3, 2, 1]).Value
        ];

        sut.Select(value => value.GetHashCode()).Distinct().Count().ShouldBeGreaterThan(1);
        var equal = NonEmptyList<int>.Create([1, 2, 3]).Value;
        sut[0].GetHashCode().ShouldBe(equal.GetHashCode());
        var withNull = NonEmptyList<string>.Create(["item", null, "item"]).Value;
        withNull.GetHashCode().ShouldBe(NonEmptyList<string>.Create(["item", null, "item"]).Value.GetHashCode());
    }

    /// <summary>Checks validation and containment at both bounds, including single-point ranges.</summary>
    /// <example><code>InclusiveRange&lt;int&gt;.Create(2, 4).Value.Contains(4)</code></example>
    [Fact]
    public void InclusiveRange_ValidatesBoundsAndIncludesBothEndpoints()
    {
        InclusiveRange<int>.Create(4, 2).IsFailure.ShouldBeTrue();
        InclusiveRange<string>.Create(null, "Z").IsFailure.ShouldBeTrue();
        InclusiveRange<string>.Create("A", null).IsFailure.ShouldBeTrue();
        InclusiveRange<string>.Create("a", "Z").IsFailure.ShouldBeTrue();

        var sut = InclusiveRange<int>.Create(2, 4).Value;
        var point = InclusiveRange<int>.Create(2, 2).Value;
        var equal = InclusiveRange<int>.Create(2, 4).Value;

        sut.Min.ShouldBe(2);
        sut.Max.ShouldBe(4);
        sut.Contains(1).ShouldBeFalse();
        sut.Contains(2).ShouldBeTrue();
        sut.Contains(3).ShouldBeTrue();
        sut.Contains(4).ShouldBeTrue();
        sut.Contains(5).ShouldBeFalse();
        sut.Equals(equal).ShouldBeTrue();
        sut.GetHashCode().ShouldBe(equal.GetHashCode());
        sut.Equals(point).ShouldBeFalse();
        point.Contains(2).ShouldBeTrue();
        point.Contains(3).ShouldBeFalse();
        InclusiveRange<string>.Create("A", "Z").Value.Contains(null).ShouldBeFalse();
    }

    /// <summary>Checks that overlap includes a shared endpoint and works in either direction.</summary>
    /// <example><code>var overlap = range.Overlaps(otherRange);</code></example>
    [Fact]
    public void InclusiveRange_OverlapsAtSharedEndpoints()
    {
        var sut = InclusiveRange<int>.Create(2, 4).Value;
        var touching = InclusiveRange<int>.Create(4, 6).Value;
        var inside = InclusiveRange<int>.Create(3, 3).Value;
        var disjoint = InclusiveRange<int>.Create(5, 6).Value;

        sut.Overlaps(touching).ShouldBeTrue();
        touching.Overlaps(sut).ShouldBeTrue();
        sut.Overlaps(inside).ShouldBeTrue();
        inside.Overlaps(sut).ShouldBeTrue();
        sut.Overlaps(disjoint).ShouldBeFalse();
        disjoint.Overlaps(sut).ShouldBeFalse();
        sut.Overlaps(null).ShouldBeFalse();
    }

    /// <summary>Checks that distinct single-point ranges spread across hash buckets.</summary>
    /// <example><code>var range = InclusiveRange&lt;int&gt;.Create(2, 2).Value;</code></example>
    [Fact]
    public void InclusiveRange_GetHashCode_PointRangesHaveVariedHashes()
    {
        var sut = Enumerable.Range(1, 2000)
            .Select(value => InclusiveRange<int>.Create(value, value).Value)
            .ToArray();

        sut.Select(value => value.GetHashCode()).Distinct().Count().ShouldBeGreaterThan(1900);
        sut.ToHashSet().Count.ShouldBe(sut.Length);
        sut[0].GetHashCode().ShouldBe(InclusiveRange<int>.Create(1, 1).Value.GetHashCode());
    }

    /// <summary>Provides a comparable string for testing ordinal ordering.</summary>
    /// <example><code>var text = new ComparableText("A");</code></example>
    public sealed class ComparableText(string value) : ComparableSingleValueObject<string>(value);
}
