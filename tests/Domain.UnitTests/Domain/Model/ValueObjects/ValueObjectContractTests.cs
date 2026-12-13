// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using BridgingIT.DevKit.Domain.Model;

/// <summary>Checks value-object type, component and hash contracts through the base API.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ValueObjectContractTests</code></example>
public class ValueObjectContractTests
{
    /// <summary>Different concrete value types cannot compare equal through an upcast.</summary>
    /// <example><code>object.Equals(quantity, amount);</code></example>
    [Fact]
    public void Equality_WithMatchingComponentsOnDifferentTypes_IsFalse()
    {
        ValueObject sut = new Components([2]);
        ValueObject other = new OtherComponents(2);

        sut.Equals(other).ShouldBeFalse();
        other.Equals(sut).ShouldBeFalse();
        (sut == other).ShouldBeFalse();
        object.Equals(sut, other).ShouldBeFalse();
    }

    /// <summary>Checks trailing components and null components in both comparison directions.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Equality_ComparesBothComponentLengths</code></example>
    [Fact]
    public void Equality_ComparesBothComponentLengths()
    {
        ValueObject sut = new Components([null, 2]);
        ValueObject shorter = new Components([null]);
        ValueObject same = new Components([null, 2]);

        sut.Equals(shorter).ShouldBeFalse();
        shorter.Equals(sut).ShouldBeFalse();
        sut.Equals(same).ShouldBeTrue();
        same.GetHashCode().ShouldBe(sut.GetHashCode());
    }

    /// <summary>Checks a deterministic hash for an empty sequence.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EmptyComponents_HashToZero</code></example>
    [Fact]
    public void EmptyComponents_HashToZero()
    {
        ValueObject sut = new Components([]);

        sut.GetHashCode().ShouldBe(0);
        sut.Equals(new Components([])).ShouldBeTrue();
    }

    private sealed class Components(object[] values) : ValueObject
    {
        protected override IEnumerable<object> GetAtomicValues() => values;
    }

    private sealed class OtherComponents(int value) : SingleValueObject<int>(value);
}
