// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Diagnostics.CodeAnalysis;

/// <summary>Defines a smart enumeration with an integer ID and a typed value.</summary>
/// <typeparam name="TValue">The type of the member's descriptive value.</typeparam>
/// <example><code>public sealed class Priority(int id, decimal weight) : Enumeration&lt;decimal&gt;(id, weight);</code></example>
public abstract class Enumeration<TValue>(int id, TValue value)
    : Enumeration<int, TValue>(id, value), IEnumeration<TValue>, IEquatable<Enumeration<TValue>>
{
    /// <summary>Creates an instance with default data for deserialization.</summary>
    /// <example><code>private Priority() : base() { }</code></example>
    protected Enumeration() : this(0, default)
    {
    }

    /// <summary>Compares two enumeration members for equality.</summary>
    /// <example><code>var matches = priority == Priority.High;</code></example>
    public static bool operator ==(Enumeration<TValue> left, Enumeration<TValue> right) =>
        (Enumeration<int, TValue>)left == right;

    /// <summary>Checks whether two enumeration members differ.</summary>
    /// <example><code>var changed = priority != Priority.High;</code></example>
    public static bool operator !=(Enumeration<TValue> left, Enumeration<TValue> right) => !(left == right);

    /// <summary>Looks up a declared member by ID.</summary>
    /// <exception cref="InvalidOperationException">The ID is unknown or distinct members share an ID.</exception>
    /// <example><code>var priority = Enumeration&lt;decimal&gt;.FromId&lt;Priority&gt;(1);</code></example>
    public static new TEnumeration FromId<TEnumeration>(int id)
        where TEnumeration : IEnumeration<TValue> => Enumeration<int, TValue>.FromId<TEnumeration>(id);

    /// <summary>Looks up the first declared member matching the value.</summary>
    /// <exception cref="InvalidOperationException">The value is unknown or distinct members share an ID.</exception>
    /// <example><code>var priority = Enumeration&lt;decimal&gt;.FromValue&lt;Priority&gt;(1m);</code></example>
    public static new TEnumeration FromValue<TEnumeration>(TValue value)
        where TEnumeration : IEnumeration<TValue> => Enumeration<int, TValue>.FromValue<TEnumeration>(value);

    /// <summary>Returns the declared member with the ID, or false and a default output on a miss.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an ID.</exception>
    /// <example><code>Enumeration&lt;decimal&gt;.TryFromId&lt;Priority&gt;(1, out var priority);</code></example>
    public static new bool TryFromId<TEnumeration>(int id, [MaybeNullWhen(false)] out TEnumeration enumeration)
        where TEnumeration : IEnumeration<TValue> => Enumeration<int, TValue>.TryFromId(id, out enumeration);

    /// <summary>Returns the first declared member matching the value, or false and a default output on a miss.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an ID.</exception>
    /// <example><code>Enumeration&lt;decimal&gt;.TryFromValue&lt;Priority&gt;(1m, out var priority);</code></example>
    public static new bool TryFromValue<TEnumeration>(TValue value, [MaybeNullWhen(false)] out TEnumeration enumeration)
        where TEnumeration : IEnumeration<TValue> => Enumeration<int, TValue>.TryFromValue(value, out enumeration);

    /// <summary>Enumerates members in public static fields declared on the requested type.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an ID.</exception>
    /// <example><code>var priorities = Enumeration&lt;decimal&gt;.GetAll&lt;Priority&gt;().ToArray();</code></example>
    public static new IEnumerable<TEnumeration> GetAll<TEnumeration>()
        where TEnumeration : IEnumeration<TValue> => Enumeration<int, TValue>.GetAll<TEnumeration>();

    /// <summary>Compares members by their concrete type and ID.</summary>
    /// <example><code>var matches = priority.Equals(Priority.High);</code></example>
    public virtual bool Equals(Enumeration<TValue> other) =>
        GetEqualityOverride(this.GetType(), typeof(Enumeration<TValue>)) == typeof(Enumeration<int, TValue>)
            ? this.Equals((Enumeration<int, TValue>)other)
            : base.Equals((Enumeration<int, TValue>)other);

    /// <summary>Uses the typed equality hook when the comparison starts from the fully generic base.</summary>
    /// <example><code>var matches = genericPriority.Equals(expectedPriority);</code></example>
    public override bool Equals(Enumeration<int, TValue> other) => other is Enumeration<TValue> member &&
        (GetEqualityOverride(this.GetType(), typeof(Enumeration<TValue>)) == typeof(Enumeration<TValue>)
            ? this.Equals(member)
            : base.Equals(other));

    /// <inheritdoc/>
    /// <example><code>var matches = object.Equals(actualPriority, expectedPriority);</code></example>
    public override bool Equals(object obj) => base.Equals(obj);

    /// <inheritdoc/>
    /// <example><code>var uniquePriorities = priorities.ToHashSet();</code></example>
    public override int GetHashCode() => base.GetHashCode();
}
