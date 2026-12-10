// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

/// <summary>Defines a smart enumeration with an integer ID and a string value.</summary>
/// <remarks>Value lookup uses ordinal, case-insensitive comparison.</remarks>
/// <example><code>public sealed class OrderStatus(int id, string label) : Enumeration(id, label);</code></example>
[DebuggerDisplay("Id={Id}, Value={Value}")]
public abstract class Enumeration(int id, string value) : Enumeration<int, string>(id, value), IEnumeration
{
    /// <summary>Creates an instance with default data for deserialization.</summary>
    /// <example><code>private OrderStatus() : base() { }</code></example>
    protected Enumeration() : this(0, null)
    {
    }

    /// <summary>Compares two enumeration members for equality.</summary>
    /// <example><code>var matches = status == OrderStatus.Draft;</code></example>
    public static bool operator ==(Enumeration left, Enumeration right) =>
        (Enumeration<int, string>)left == right;

    /// <summary>Checks whether two enumeration members differ.</summary>
    /// <example><code>var changed = status != OrderStatus.Draft;</code></example>
    public static bool operator !=(Enumeration left, Enumeration right) => !(left == right);

    /// <summary>Looks up a declared member by integer ID.</summary>
    /// <exception cref="InvalidOperationException">The ID is unknown or distinct members share an ID.</exception>
    /// <example><code>var status = Enumeration.FromId&lt;OrderStatus&gt;(1);</code></example>
    public static new TEnumeration FromId<TEnumeration>(int id)
        where TEnumeration : IEnumeration => Enumeration<int, string>.FromId<TEnumeration>(id);

    /// <summary>Looks up the first declared member whose value matches, ignoring case.</summary>
    /// <exception cref="InvalidOperationException">The value is unknown or distinct members share an ID.</exception>
    /// <example><code>var status = Enumeration.FromValue&lt;OrderStatus&gt;("draft");</code></example>
    public static new TEnumeration FromValue<TEnumeration>(string value)
        where TEnumeration : IEnumeration =>
        TryFromValue<TEnumeration>(value, out var member) ? member : Unknown<TEnumeration>(value, "value");

    /// <summary>Returns the declared member with the ID, or false and a default output on a miss.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an ID.</exception>
    /// <example><code>Enumeration.TryFromId&lt;OrderStatus&gt;(1, out var status);</code></example>
    public static new bool TryFromId<TEnumeration>(int id, [MaybeNullWhen(false)] out TEnumeration enumeration)
        where TEnumeration : IEnumeration => Enumeration<int, string>.TryFromId(id, out enumeration);

    /// <summary>Returns the first declared member matching the value case-insensitively, or false on a miss.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an ID.</exception>
    /// <example><code>Enumeration.TryFromValue&lt;OrderStatus&gt;("draft", out var status);</code></example>
    public static new bool TryFromValue<TEnumeration>(string value, [MaybeNullWhen(false)] out TEnumeration enumeration)
        where TEnumeration : IEnumeration => TryFromValue(value, StringComparer.OrdinalIgnoreCase, out enumeration);

    /// <summary>Enumerates members in public static fields declared on the requested type.</summary>
    /// <exception cref="InvalidOperationException">Distinct members share an ID.</exception>
    /// <example><code>var statuses = Enumeration.GetAll&lt;OrderStatus&gt;().ToArray();</code></example>
    public static new IEnumerable<TEnumeration> GetAll<TEnumeration>()
        where TEnumeration : IEnumeration => Enumeration<int, string>.GetAll<TEnumeration>();

    /// <summary>Compares members by concrete type and ID.</summary>
    /// <example><code>var matches = status.Equals(OrderStatus.Draft);</code></example>
    public new virtual bool Equals(Enumeration other) =>
        GetEqualityOverride(this.GetType(), typeof(Enumeration)) == typeof(Enumeration<int, string>)
            ? this.Equals((Enumeration<int, string>)other)
            : base.Equals((Enumeration<int, string>)other);

    /// <summary>Uses the legacy typed equality hook when the comparison starts from the generic base.</summary>
    /// <example><code>var matches = genericStatus.Equals(expectedStatus);</code></example>
    public override bool Equals(Enumeration<int, string> other) => other is Enumeration member &&
        (GetEqualityOverride(this.GetType(), typeof(Enumeration)) == typeof(Enumeration)
            ? this.Equals(member)
            : base.Equals(other));

    /// <inheritdoc/>
    /// <example><code>var matches = object.Equals(actualStatus, expectedStatus);</code></example>
    public override bool Equals(object obj) => base.Equals(obj);

    /// <inheritdoc/>
    /// <example><code>var uniqueStatuses = statuses.ToHashSet();</code></example>
    public override int GetHashCode() => base.GetHashCode();
}
