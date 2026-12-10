// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

/// <summary>Orders immutable scalar value objects of the same concrete type.</summary>
/// <typeparam name="TValue">An immutable scalar whose ordering agrees with its equality.</typeparam>
/// <remarks>Strings use ordinal ordering. Other scalars use their default comparer.</remarks>
/// <example><code>var smallest = orderedQuantities.Order().First();</code></example>
public abstract class ComparableSingleValueObject<TValue> : SingleValueObject<TValue>,
    IComparable<ComparableSingleValueObject<TValue>>, IComparable
    where TValue : IComparable<TValue>
{
    private static readonly IComparer<TValue> ValueComparer = typeof(TValue) == typeof(string)
        ? (IComparer<TValue>)(object)StringComparer.Ordinal
        : Comparer<TValue>.Default;

    /// <summary>Stores the scalar that the derived type has validated and normalized.</summary>
    /// <example><code>private OrderedQuantity(int value) : base(value) { }</code></example>
    protected ComparableSingleValueObject(TValue value) : base(value) { }

    /// <summary>Determines whether the left value sorts before the right value.</summary>
    /// <example><code>var less = lowerQuantity &lt; higherQuantity;</code></example>
    public static bool operator <(ComparableSingleValueObject<TValue> left, ComparableSingleValueObject<TValue> right) =>
        Comparer<ComparableSingleValueObject<TValue>>.Default.Compare(left, right) < 0;

    /// <summary>Determines whether the left value sorts at or before the right value.</summary>
    /// <example><code>var withinLimit = quantity &lt;= maximum;</code></example>
    public static bool operator <=(ComparableSingleValueObject<TValue> left, ComparableSingleValueObject<TValue> right) =>
        Comparer<ComparableSingleValueObject<TValue>>.Default.Compare(left, right) <= 0;

    /// <summary>Determines whether the left value sorts after the right value.</summary>
    /// <example><code>var greater = higherQuantity &gt; lowerQuantity;</code></example>
    public static bool operator >(ComparableSingleValueObject<TValue> left, ComparableSingleValueObject<TValue> right) =>
        Comparer<ComparableSingleValueObject<TValue>>.Default.Compare(left, right) > 0;

    /// <summary>Determines whether the left value sorts at or after the right value.</summary>
    /// <example><code>var meetsMinimum = quantity &gt;= minimum;</code></example>
    public static bool operator >=(ComparableSingleValueObject<TValue> left, ComparableSingleValueObject<TValue> right) =>
        Comparer<ComparableSingleValueObject<TValue>>.Default.Compare(left, right) >= 0;

    /// <summary>Compares the scalar with that of another instance of the same concrete type.</summary>
    /// <param name="other">The value object to compare. Null sorts before every instance.</param>
    /// <returns>A negative number, zero, or a positive number according to relative order.</returns>
    /// <exception cref="ArgumentException"><paramref name="other"/> has a different concrete type.</exception>
    /// <example><code>var order = quantity.CompareTo(otherQuantity);</code></example>
    public int CompareTo(ComparableSingleValueObject<TValue> other)
    {
        if (other is null)
        {
            return 1;
        }

        if (GetUnproxiedType(this) != GetUnproxiedType(other))
        {
            throw new ArgumentException("Only value objects of the same type can be compared.", nameof(other));
        }

        return ValueComparer.Compare(this.Value, other.Value);
    }

    int IComparable.CompareTo(object obj) => obj is null || obj is ComparableSingleValueObject<TValue>
        ? this.CompareTo((ComparableSingleValueObject<TValue>)obj)
        : throw new ArgumentException("Only value objects of the same type can be compared.", nameof(obj));
}
