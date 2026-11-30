// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

using System.Diagnostics;

#pragma warning disable SA1313 // Parameter names should begin with lower-case letter

/// <summary>
/// Represents the logical key of a document with case-insensitive, trimmed partition and row keys.
/// </summary>
/// <param name="PartitionKey">The partition that groups related documents.</param>
/// <param name="RowKey">The key that uniquely identifies the document within the partition.</param>
/// <example>
/// <code>
/// var key = new DocumentKey("customers", "42");
/// await documents.UpsertAsync(key, customer, cancellationToken: cancellationToken);
/// </code>
/// </example>
[DebuggerDisplay("PartitionKey={PartitionKey}, RowKey={RowKey}")]
public readonly record struct DocumentKey(string PartitionKey, string RowKey)
{
    private readonly string partitionKey = Normalize(PartitionKey);
    private readonly string rowKey = Normalize(RowKey);

    /// <summary>Gets the trimmed, lowercase partition key.</summary>
    /// <example><code>var partition = new DocumentKey(" Customers ", "42").PartitionKey; // customers</code></example>
    public string PartitionKey
    {
        get => this.partitionKey;
        init => this.partitionKey = Normalize(value);
    }

    /// <summary>Gets the trimmed, lowercase row key.</summary>
    /// <example><code>var row = new DocumentKey("customers", " INV-42 ").RowKey; // inv-42</code></example>
    public string RowKey
    {
        get => this.rowKey;
        init => this.rowKey = Normalize(value);
    }

    internal static string Normalize(string value) => value?.Trim().ToLowerInvariant();
}

#pragma warning restore SA1313 // Parameter names should begin with lower-case letter
