// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation;

using BridgingIT.DevKit.Common;
using Serilog.Core;
using Serilog.Events;

/// <summary>Attaches the shared logical node and exact process run to each log event.</summary>
/// <remarks>The identity and immutable properties are captured once. Event properties with these names are replaced by the canonical values.</remarks>
/// <example><code>loggerConfiguration.Enrich.With(new NodeIdentityEnricher(identities));</code></example>
public sealed class NodeIdentityEnricher : ILogEventEnricher
{
    private readonly LogEventProperty nodeId;
    private readonly LogEventProperty runId;

    /// <summary>Captures the same descriptor used by Metrics and Profiling without creating another identity.</summary>
    /// <param name="identities">The application's shared identity provider.</param>
    /// <example><code>var enricher = new NodeIdentityEnricher(services.GetRequiredService&lt;INodeIdentityProvider&gt;());</code></example>
    public NodeIdentityEnricher(INodeIdentityProvider identities)
    {
        ArgumentNullException.ThrowIfNull(identities);
        var current = identities.GetCurrent();
        this.nodeId = new("NodeId", new ScalarValue(current.NodeId));
        this.runId = new("RunId", new ScalarValue(current.RunId.ToString("N")));
    }

    /// <inheritdoc />
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        logEvent.AddOrUpdateProperty(this.nodeId);
        logEvent.AddOrUpdateProperty(this.runId);
    }
}
