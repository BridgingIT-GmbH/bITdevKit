// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

/// <summary>Stores an immutable scalar as the sole equality component for a concrete value object.</summary>
/// <typeparam name="TValue">The type of the immutable scalar.</typeparam>
/// <remarks>
/// DevKit JSON options reconstruct a concrete subclass through its public static Create(TValue) factory
/// when it returns that subclass or its Result. This preserves factory validation and normalization.
/// </remarks>
/// <example>
/// <code>
/// public sealed class Quantity : SingleValueObject&lt;int&gt;
/// {
///     private Quantity(int value) : base(value) { }
///
///     public static Result&lt;Quantity&gt; Create(int value) => value > 0
///         ? Result&lt;Quantity&gt;.Success(new Quantity(value))
///         : Result&lt;Quantity&gt;.Failure("Quantity must be positive.");
/// }
/// </code>
/// </example>
[JsonFactory(nameof(Value))]
public abstract class SingleValueObject<TValue> : ValueObject
{
    /// <summary>Stores a scalar that the derived type has already validated and normalized.</summary>
    /// <param name="value">The value used for equality and persistence.</param>
    /// <example><code>private Quantity(int value) : base(value) { }</code></example>
    protected SingleValueObject(TValue value) => this.Value = value;

    /// <summary>Gets the scalar value.</summary>
    /// <example><code>var units = quantity.Value;</code></example>
    public TValue Value { get; }

    /// <summary>Yields the scalar as the only equality component.</summary>
    /// <example><code>quantity.Equals(otherQuantity);</code></example>
    protected sealed override IEnumerable<object> GetAtomicValues()
    {
        yield return this.Value;
    }
}
