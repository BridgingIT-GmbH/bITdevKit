// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>
/// Identifies a blob by its case-insensitive, trimmed container and name.
/// </summary>
/// <example>
/// <code>
/// var key = new BlobKey("reports", "2026/06/report.pdf");
/// </code>
/// </example>
public sealed record BlobKey
{
    private readonly string container;
    private readonly string name;

    /// <summary>
    /// Initializes a new instance of the <see cref="BlobKey" /> class.
    /// </summary>
    /// <param name="container">The logical top-level blob container.</param>
    /// <param name="name">The path-like blob name inside the container.</param>
    /// <example>
    /// <code>
    /// var key = new BlobKey("exports", "customer/42/export.csv");
    /// </code>
    /// </example>
    public BlobKey(string container, string name)
    {
        this.Container = container;
        this.Name = name;
    }

    /// <summary>
    /// Gets the trimmed, lowercase logical container.
    /// </summary>
    /// <example>
    /// <code>
    /// var container = key.Container;
    /// </code>
    /// </example>
    public string Container
    {
        get => this.container;
        init => this.container = Normalize(value);
    }

    /// <summary>
    /// Gets the trimmed, lowercase blob name inside the container.
    /// </summary>
    /// <example>
    /// <code>
    /// var name = key.Name;
    /// </code>
    /// </example>
    public string Name
    {
        get => this.name;
        init => this.name = Normalize(value);
    }

    /// <summary>Trims surrounding whitespace and lowercases a blob identifier using the invariant culture.</summary>
    /// <param name="value">The container, name, or prefix to normalize.</param>
    /// <returns>The canonical identifier, or null when the input is null.</returns>
    /// <example><code>var container = BlobKey.Normalize(" Reports "); // reports</code></example>
    public static string Normalize(string value) => value?.Trim().ToLowerInvariant();
}
