// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

using System.Collections;

/// <summary>An immutable snapshot of an ordered sequence with at least one element.</summary>
/// <typeparam name="T">The type of each element.</typeparam>
/// <remarks>Equality and hashing use the elements in order. Use immutable elements to keep both stable.</remarks>
/// <example><code>var receipt = NonEmptyList&lt;ReceiptLine&gt;.Create(proposedLines);</code></example>
[JsonFactory]
public sealed class NonEmptyList<T> : ValueObject, IReadOnlyList<T>
{
    private readonly T[] items;

    private int? cachedHashCode;

    private NonEmptyList(T[] items) => this.items = items;

    /// <summary>Gets the number of elements, which is always at least one.</summary>
    /// <example><code>var lineCount = receipt.Count;</code></example>
    public int Count => this.items.Length;

    /// <summary>Gets the element at the given zero-based index.</summary>
    /// <example><code>var firstLine = receipt[0];</code></example>
    public T this[int index] => this.items[index];

    /// <summary>Copies the input in order and fails if it is null or empty.</summary>
    /// <example><code>var receipt = NonEmptyList&lt;ReceiptLine&gt;.Create(proposedLines);</code></example>
    public static Result<NonEmptyList<T>> Create(IEnumerable<T> items)
    {
        var snapshot = items?.ToArray();
        return snapshot is { Length: > 0 }
            ? Result<NonEmptyList<T>>.Success(new NonEmptyList<T>(snapshot))
            : Result<NonEmptyList<T>>.Failure("The list must contain at least one item.");
    }

    /// <summary>Enumerates the elements in their original order.</summary>
    /// <example><code>foreach (var line in receipt) { Process(line); }</code></example>
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)this.items).GetEnumerator();

    /// <summary>Returns a cached hash code that accounts for the elements and their order.</summary>
    /// <returns>A hash code for the ordered sequence.</returns>
    /// <example><code>var uniqueReceipts = receipts.ToHashSet();</code></example>
    public override int GetHashCode()
    {
        if (this.cachedHashCode.HasValue)
        {
            return this.cachedHashCode.Value;
        }

        var hashCode = new HashCode();
        foreach (var item in this.items)
        {
            hashCode.Add(item);
        }

        var result = hashCode.ToHashCode();
        this.cachedHashCode = result;
        return result;
    }

    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    /// <summary>Yields each element as an equality component in list order.</summary>
    /// <example><code>var sameReceipt = receipt.Equals(otherReceipt);</code></example>
    protected override IEnumerable<object> GetAtomicValues()
    {
        foreach (var item in this.items)
        {
            yield return item;
        }
    }
}
