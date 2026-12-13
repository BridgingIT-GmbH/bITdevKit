// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies a logical application node and one execution of its process.</summary>
/// <example><code>var run = identities.GetCurrent(); Console.WriteLine($"{run.NodeId}: {run.RunId}");</code></example>
public sealed record NodeRun
{
    /// <summary>Gets the normalized logical identity retained across process restarts.</summary>
    /// <example><code>var nodeId = run.NodeId;</code></example>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>Gets the identity unique to this process execution.</summary>
    /// <example><code>var runId = run.RunId;</code></example>
    public Guid RunId { get; init; }

    /// <summary>Gets the original machine or container host name.</summary>
    /// <example><code>var host = run.HostName;</code></example>
    public string HostName { get; init; } = string.Empty;

    /// <summary>Gets the optional operational display label.</summary>
    /// <example><code>var label = run.DisplayName;</code></example>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>Gets the operating system process identifier.</summary>
    /// <example><code>var pid = run.ProcessId;</code></example>
    public int ProcessId { get; init; }

    /// <summary>Gets the actual process start time in UTC.</summary>
    /// <example><code>var started = run.ProcessStartedUtc;</code></example>
    public DateTimeOffset ProcessStartedUtc { get; init; }

    /// <summary>Gets the bounded application version captured at startup.</summary>
    /// <example><code>var version = run.ApplicationVersion;</code></example>
    public string ApplicationVersion { get; init; } = string.Empty;
}
