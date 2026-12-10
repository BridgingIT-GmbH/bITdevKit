// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

/// <summary>An immutable interval that includes both bounds.</summary>
/// <typeparam name="T">An immutable value whose ordering agrees with its equality.</typeparam>
/// <remarks>Strings use ordinal ordering. Other values use their default comparer.</remarks>
/// <example><code>var limits = InclusiveRange&lt;decimal&gt;.Create(0m, 250m);</code></example>
[JsonFactory(nameof(Min), nameof(Max))]
public sealed class InclusiveRange<T> : ValueObject
    where T : IComparable<T>
{
    private static readonly IComparer<T> ValueComparer = typeof(T) == typeof(string)
        ? (IComparer<T>)(object)StringComparer.Ordinal
        : Comparer<T>.Default;

    private InclusiveRange(T min, T max)
    {
        this.Min = min;
        this.Max = max;
    }

    /// <summary>Gets the included lower bound.</summary>
    /// <example><code>var minimum = limits.Min;</code></example>
    public T Min { get; }

    /// <summary>Gets the included upper bound.</summary>
    /// <example><code>var maximum = limits.Max;</code></example>
    public T Max { get; }

    /// <summary>Creates a range from non-null bounds with the minimum at or below the maximum.</summary>
    /// <example><code>var limits = InclusiveRange&lt;decimal&gt;.Create(0m, 250m);</code></example>
    public static Result<InclusiveRange<T>> Create(T min, T max) =>
        min is null || max is null || ValueComparer.Compare(min, max) > 0
            ? Result<InclusiveRange<T>>.Failure("The range needs both bounds in ascending order.")
            : Result<InclusiveRange<T>>.Success(new InclusiveRange<T>(min, max));

    /// <summary>Determines whether the given non-null value lies within the range, including its bounds.</summary>
    /// <example><code>var withinLimit = limits.Contains(250m);</code></example>
    public bool Contains(T value) => value is not null &&
        ValueComparer.Compare(this.Min, value) <= 0 && ValueComparer.Compare(value, this.Max) <= 0;

    /// <summary>Determines whether two ranges share any value, including a common bound.</summary>
    /// <example><code>var overlap = limits.Overlaps(otherLimits);</code></example>
    public bool Overlaps(InclusiveRange<T> other) => other is not null &&
        ValueComparer.Compare(this.Min, other.Max) <= 0 && ValueComparer.Compare(other.Min, this.Max) <= 0;

    /// <summary>Returns a hash code that combines the lower bound followed by the upper bound.</summary>
    /// <returns>A hash code for the two ordered bounds.</returns>
    /// <example><code>var uniqueBands = bands.ToHashSet();</code></example>
    public override int GetHashCode() => HashCode.Combine(this.Min, this.Max);

    /// <summary>Yields the two bounds as equality components.</summary>
    /// <example><code>var sameLimits = limits.Equals(otherLimits);</code></example>
    protected override IEnumerable<object> GetAtomicValues()
    {
        yield return this.Min;
        yield return this.Max;
    }
}
