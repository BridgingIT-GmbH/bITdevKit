// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Simulates independent process starts without changing the production process identity.</summary>
/// <example><code>var identities = new TestNodeIdentityProvider(clock);</code></example>
public sealed class TestNodeIdentityProvider : INodeIdentityProvider
{
    private readonly NodeRun current;
    private readonly ProfilingNode profiling;

    /// <summary>Creates a simulated process with deterministic clock metadata and a unique run.</summary>
    /// <example><code>var identities = new TestNodeIdentityProvider(clock, "worker-a", "1.2.3");</code></example>
    public TestNodeIdentityProvider(TimeProvider timeProvider = null, string displayName = null, string applicationVersion = null, string nodeId = "test_node")
    {
        this.current = new NodeIdentityProvider().GetCurrent() with
        {
            NodeId = nodeId,
            RunId = Guid.NewGuid(),
            ProcessStartedUtc = (timeProvider ?? TimeProvider.System).GetUtcNow(),
            DisplayName = displayName ?? Environment.MachineName,
            ApplicationVersion = applicationVersion ?? "test"
        };

        this.profiling = this.current.ToProfilingNode();
    }

    /// <inheritdoc />
    public NodeRun GetCurrent() => this.current;

    /// <summary>Gets the cached fixture projection used by Profiling contract scenarios.</summary>
    /// <example><code>var node = identities.GetNode();</code></example>
    public ProfilingNode GetNode() => this.profiling;
}
