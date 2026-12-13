// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Maps the shared process descriptor to Profiling's retained run metadata.</summary>
/// <example><code>var node = identities.GetCurrent().ToProfilingNode();</code></example>
public static class ProfilingNodeMapping
{
    /// <summary>Preserves the complete process identity and stable logical node in a profiling record.</summary>
    /// <example><code>var descriptor = current.ToProfilingNode();</code></example>
    public static ProfilingNode ToProfilingNode(this NodeRun current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return new()
        {
            Identity = new(current.RunId, current.RunId.ToString("N")),
            NodeId = current.NodeId,
            HostName = current.HostName,
            DisplayName = current.DisplayName,
            ProcessId = current.ProcessId,
            ProcessStartedUtc = current.ProcessStartedUtc,
            ApplicationVersion = current.ApplicationVersion
        };
    }
}
