// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Distinguishes process activity from an application resource observed by a collector.</summary>
/// <example><code>var kind = MetricsOwnershipKind.SharedResource;</code></example>
public enum MetricsOwnershipKind
{
    /// <summary>A measurement belongs to one logical node and process execution.</summary>
    NodeRun,

    /// <summary>A measurement belongs to one shared physical resource independently of its collector.</summary>
    SharedResource
}

/// <summary>Identifies the owner of measurements independently of their feature and scope dimensions.</summary>
/// <param name="Kind">The ownership category.</param>
/// <param name="NodeId">The normalized logical node for process measurements.</param>
/// <param name="RunId">The complete process run for process measurements.</param>
/// <param name="ResourceId">The opaque shared resource key, otherwise empty.</param>
/// <example><code>var owner = MetricsOwner.ForRun(identities.GetCurrent());</code></example>
public sealed record MetricsOwner(MetricsOwnershipKind Kind, string NodeId, Guid RunId, string ResourceId)
{
    /// <summary>Gets the stable bounded index key for the complete owner.</summary>
    /// <example><code>var key = owner.Key;</code></example>
    public string Key => MetricsStorageIdentity.Hash(this.Kind.ToString(), this.NodeId, this.RunId.ToString("N"), this.ResourceId);

    /// <summary>Identifies activity produced by the supplied process.</summary>
    /// <example><code>var owner = MetricsOwner.ForRun(current);</code></example>
    public static MetricsOwner ForRun(NodeRun current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (current.RunId == Guid.Empty || NodeIdentityProvider.Normalize(current.NodeId) != current.NodeId) throw new ArgumentException("A normalized node and non-empty run are required.", nameof(current));
        return new(MetricsOwnershipKind.NodeRun, current.NodeId, current.RunId, string.Empty);
    }

    /// <summary>Identifies one already resolved opaque physical resource.</summary>
    /// <example><code>var owner = MetricsOwner.ForResource(MetricsStorageIdentity.Hash("catalog", "documents"));</code></example>
    public static MetricsOwner ForResource(string resourceId)
    {
        if (!MetricsStorageIdentity.IsKey(resourceId)) throw new ArgumentException("A resource must have a canonical SHA-256 identity.", nameof(resourceId));
        return new(MetricsOwnershipKind.SharedResource, string.Empty, Guid.Empty, resourceId);
    }

    /// <summary>Checks that fields match exactly one supported ownership category.</summary>
    /// <example><code>if (!owner.IsValid()) return Result.Failure("invalid-owner");</code></example>
    public bool IsValid()
    {
        if (this.NodeId is null || this.ResourceId is null) return false;
        if (this.Kind == MetricsOwnershipKind.SharedResource) return this.NodeId.Length == 0 && this.RunId == Guid.Empty && MetricsStorageIdentity.IsKey(this.ResourceId);
        if (this.Kind != MetricsOwnershipKind.NodeRun || this.RunId == Guid.Empty || this.ResourceId.Length != 0) return false;
        try { return NodeIdentityProvider.Normalize(this.NodeId) == this.NodeId; }
        catch (ArgumentException) { return false; }
    }
}
