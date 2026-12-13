// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Applies explicit shared identity configuration after appsettings.</summary>
/// <example><code>services.AddNodeIdentity(section, o => o.NodeId("worker_a").DisplayName("Worker A"));</code></example>
public sealed class NodeIdentityOptionsBuilder(NodeIdentityOptions options)
{
    /// <summary>Sets the stable logical node override.</summary>
    /// <example><code>builder.NodeId("worker_a");</code></example>
    public NodeIdentityOptionsBuilder NodeId(string value) { options.SetExplicit(nameof(options.NodeId), value); return this; }

    /// <summary>Sets the bounded display name.</summary>
    /// <example><code>builder.DisplayName("Orders worker");</code></example>
    public NodeIdentityOptionsBuilder DisplayName(string value) { options.SetExplicit(nameof(options.DisplayName), value); return this; }

    /// <summary>Sets the bounded application version.</summary>
    /// <example><code>builder.ApplicationVersion("2.1.0");</code></example>
    public NodeIdentityOptionsBuilder ApplicationVersion(string value) { options.SetExplicit(nameof(options.ApplicationVersion), value); return this; }
}
