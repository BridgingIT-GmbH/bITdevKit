// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Selects logical node contributions without restricting shared-resource visibility.</summary>
/// <param name="NodeId">A normalized logical node or null for All nodes.</param>
/// <param name="RunId">An optional process execution within the selected node.</param>
/// <param name="AllNodes">Whether every available logical node is explicitly selected.</param>
/// <example><code>var selection = new MetricsViewSelection("worker_a");</code></example>
public sealed record MetricsViewSelection(string NodeId = null, Guid? RunId = null, bool AllNodes = false)
{
    /// <summary>Gets the exact cache and continuation identity for the selection.</summary>
    /// <example><code>var key = selection.Key;</code></example>
    public string Key => MetricsStorageIdentity.Hash(this.NodeId, this.RunId?.ToString("N"), this.AllNodes.ToString());

    /// <summary>Validates an explicit selection after resolving the initial local default.</summary>
    /// <example><code>selection.Validate();</code></example>
    public void Validate()
    {
        if (this.AllNodes)
        {
            if (this.NodeId is not null || this.RunId is not null) throw new ArgumentException("All nodes cannot be combined with a node or run filter.");
            return;
        }

        if (this.NodeId is null || NodeIdentityProvider.Normalize(this.NodeId) != this.NodeId || this.RunId == Guid.Empty) throw new ArgumentException("Select a normalized logical node and an optional non-empty run.");
    }
}
