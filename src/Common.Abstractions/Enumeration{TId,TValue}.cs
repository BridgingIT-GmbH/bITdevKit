// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

/// <summary>Defines a smart enumeration with a comparable ID and a descriptive value.</summary>
/// <typeparam name="TId">The comparable identifier type.</typeparam>
/// <typeparam name="TValue">The value associated with a member.</typeparam>
/// <remarks>Default equality uses the concrete type and ID. Declare members in public static fields.</remarks>
/// <example><code>public sealed class OrderStatus(string id, string label) : Enumeration&lt;string, string&gt;(id, label);</code></example>
[DebuggerDisplay("Id={Id}")]
public abstract partial class Enumeration<TId, TValue>(TId id, TValue value) : IEnumeration<TId, TValue>
    where TId : IComparable
{
    private TId identifier = id;

    /// <summary>Creates an instance with default data for deserialization.</summary>
    /// <example><code>private OrderStatus() : base() { }</code></example>
    protected Enumeration() : this(default, default)
    {
    }

    /// <summary>Gets the identifier used for lookup, equality, and persistence.</summary>
    /// <example><code>var storedId = order.Status.Id;</code></example>
    public TId Id
    {
        get => this.identifier;
        protected set
        {
            this.identifier = value;
            if (IdentifierRevisions.TryGetValue(this.GetType(), out var revision))
            {
                Interlocked.Increment(ref revision.Value);
            }
        }
    }

    /// <summary>Gets the value used for display and value lookup.</summary>
    /// <example><code>var label = order.Status.Value;</code></example>
    public TValue Value { get; protected set; } = value;

    /// <summary>Compares enumeration members for equality.</summary>
    /// <example><code>var matches = actualStatus == expectedStatus;</code></example>
    public static bool operator ==(Enumeration<TId, TValue> left, Enumeration<TId, TValue> right) =>
        ReferenceEquals(left, right) || (left is not null && right is not null && left.Equals(right));

    /// <summary>Checks whether enumeration members differ.</summary>
    /// <example><code>var changed = previousStatus != currentStatus;</code></example>
    public static bool operator !=(Enumeration<TId, TValue> left, Enumeration<TId, TValue> right) => !(left == right);

    /// <summary>Enumerates members in public static fields declared on the requested type.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an identifier.</exception>
    /// <example><code>var statuses = Enumeration&lt;string, string&gt;.GetAll&lt;OrderStatus&gt;().ToArray();</code></example>
    public static IEnumerable<TEnumeration> GetAll<TEnumeration>()
        where TEnumeration : IEnumeration<TId, TValue>
    {
        foreach (var member in Catalog<TEnumeration>.Get().Members)
        {
            yield return member;
        }
    }

    /// <summary>Looks up the declared member with the supplied identifier.</summary>
    /// <exception cref="InvalidOperationException">The ID is unknown or distinct members share an ID.</exception>
    /// <example><code>var status = Enumeration&lt;string, string&gt;.FromId&lt;OrderStatus&gt;("draft");</code></example>
    public static TEnumeration FromId<TEnumeration>(TId id)
        where TEnumeration : IEnumeration<TId, TValue> =>
        TryFromId<TEnumeration>(id, out var member) ? member : Unknown<TEnumeration>(id, "id");

    /// <summary>Looks up the first declared member with the supplied value.</summary>
    /// <exception cref="InvalidOperationException">The value is unknown or distinct members share an ID.</exception>
    /// <example><code>var status = Enumeration&lt;string, string&gt;.FromValue&lt;OrderStatus&gt;("Draft");</code></example>
    public static TEnumeration FromValue<TEnumeration>(TValue value)
        where TEnumeration : IEnumeration<TId, TValue> =>
        TryFromValue<TEnumeration>(value, out var member) ? member : Unknown<TEnumeration>(value, "value");

    /// <summary>Returns the declared member with the ID, or false and a default output when the ID is unknown.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an ID.</exception>
    /// <example><code>Enumeration&lt;string, string&gt;.TryFromId&lt;OrderStatus&gt;("draft", out var status);</code></example>
    public static bool TryFromId<TEnumeration>(TId id, [MaybeNullWhen(false)] out TEnumeration enumeration)
        where TEnumeration : IEnumeration<TId, TValue>
    {
        if (Catalog<TEnumeration>.Get().ById.TryGetValue(new Identifier(id), out var entry))
        {
            enumeration = entry.Member;
            return true;
        }

        enumeration = default;
        return false;
    }

    /// <summary>Returns the first declared member with the value, or false and a default output on a miss.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an ID.</exception>
    /// <example><code>Enumeration&lt;string, string&gt;.TryFromValue&lt;OrderStatus&gt;("Draft", out var status);</code></example>
    public static bool TryFromValue<TEnumeration>(TValue value, [MaybeNullWhen(false)] out TEnumeration enumeration)
        where TEnumeration : IEnumeration<TId, TValue> =>
        TryFromValue(value, EqualityComparer<TValue>.Default, out enumeration);

    /// <summary>Formats the member's value, using an empty string when the value is null.</summary>
    /// <example><code>var label = order.Status.ToString();</code></example>
    public override string ToString() => this.Value?.ToString() ?? string.Empty;

    /// <summary>Compares enumeration members by concrete type and identifier.</summary>
    /// <example><code>var matches = actualStatus.Equals(expectedStatus);</code></example>
    public virtual bool Equals(Enumeration<TId, TValue> other) =>
        other is not null && this.GetType() == other.GetType() && EqualityComparer<TId>.Default.Equals(this.Id, other.Id);

    /// <summary>Compares this member with an integer-ID, string-valued enumeration.</summary>
    /// <example><code>var matches = genericStatus.Equals(legacyStatus);</code></example>
    public bool Equals(Enumeration other) =>
        (object)other is Enumeration<TId, TValue> member && this.Equals(member);

    /// <summary>Compares the object with this enumeration member.</summary>
    /// <example><code>var matches = object.Equals(actualStatus, expectedStatus);</code></example>
    public override bool Equals(object obj) =>
        ReferenceEquals(this, obj) || (obj is Enumeration<TId, TValue> other && this.Equals(other));

    /// <summary>Hashes the concrete type and identifier.</summary>
    /// <example><code>var uniqueStatuses = statuses.ToHashSet();</code></example>
    public override int GetHashCode() => HashCode.Combine(this.GetType(), this.Id);

    /// <summary>Orders members of the same concrete type by ID, using ordinal ordering for strings.</summary>
    /// <exception cref="ArgumentException">The other object has a different concrete type.</exception>
    /// <example><code>var precedes = draft.CompareTo(submitted) &lt; 0;</code></example>
    public int CompareTo(object other)
    {
        if (other is null)
        {
            return 1;
        }

        if (other.GetType() != this.GetType())
        {
            throw new ArgumentException($"Object must be of type {this.GetType()}.", nameof(other));
        }

        var otherId = ((Enumeration<TId, TValue>)other).Id;
        return typeof(TId) == typeof(string)
            ? StringComparer.Ordinal.Compare((string)(object)this.Id, (string)(object)otherId)
            : Comparer<TId>.Default.Compare(this.Id, otherId);
    }

    private protected static bool TryFromValue<TEnumeration>(
        TValue value,
        IEqualityComparer<TValue> comparer,
        [MaybeNullWhen(false)] out TEnumeration enumeration)
        where TEnumeration : IEnumeration<TId, TValue>
    {
        foreach (var member in Catalog<TEnumeration>.Get().Members)
        {
            if (comparer.Equals(member.Value, value))
            {
                enumeration = member;
                return true;
            }
        }

        enumeration = default;
        return false;
    }

    private protected static TEnumeration Unknown<TEnumeration>(object value, string subject) =>
        throw new InvalidOperationException($"'{value}' is not a valid {subject} for {typeof(TEnumeration)}");
}
