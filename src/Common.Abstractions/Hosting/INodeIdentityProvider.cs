// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Provides the cached process descriptor shared by independent application features.</summary>
/// <example><code>NodeRun current = identities.GetCurrent();</code></example>
public interface INodeIdentityProvider
{
    /// <summary>Gets the immutable current node and process identity without I/O.</summary>
    /// <example><code>var nodeId = identities.GetCurrent().NodeId;</code></example>
    NodeRun GetCurrent();
}
