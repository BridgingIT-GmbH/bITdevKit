// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using System.Reflection;
using System.Text;

/// <summary>Caches one feature-neutral descriptor using a process-wide run identifier.</summary>
/// <example><code>var current = new NodeIdentityProvider().GetCurrent();</code></example>
public sealed class NodeIdentityProvider : INodeIdentityProvider
{
    private static readonly Guid ProcessRunId = Guid.NewGuid();
    private static readonly DateTimeOffset ProcessStartedUtc = GetProcessStartedUtc();
    private readonly NodeRun current;

    /// <summary>Captures process metadata and freezes the configured logical identity.</summary>
    /// <example><code>var provider = new NodeIdentityProvider(new() { NodeId = "worker_a" });</code></example>
    public NodeIdentityProvider(NodeIdentityOptions options = null)
    {
        options ??= new();
        options.Freeze();
        var assembly = Assembly.GetEntryAssembly();
        this.current = new()
        {
            NodeId = Normalize(options.NodeId ?? Environment.MachineName),
            RunId = ProcessRunId,
            HostName = Bound(Environment.MachineName),
            DisplayName = Bound(options.DisplayName ?? Environment.MachineName),
            ProcessId = Environment.ProcessId,
            ProcessStartedUtc = ProcessStartedUtc,
            ApplicationVersion = Bound(options.ApplicationVersion ?? assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly?.GetName().Version?.ToString())
        };
    }

    /// <inheritdoc />
    public NodeRun GetCurrent() => this.current;

    /// <summary>Normalizes an identity to bounded lowercase ASCII words separated by underscores.</summary>
    /// <example><code>var id = NodeIdentityProvider.Normalize("BUILD-01.example"); // build_01_example</code></example>
    public static string Normalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var result = new StringBuilder(Math.Min(value.Length, 129));
        var separator = false;
        foreach (var character in value)
        {
            var normalized = char.ToLowerInvariant(character);
            if (normalized is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (separator && result.Length > 0) result.Append('_');
                result.Append(normalized);
                separator = false;
                if (result.Length > 128) throw new ArgumentException("Normalized node identity exceeds 128 characters.", nameof(value));
            }
            else separator = true;
        }

        if (result.Length == 0) throw new ArgumentException("Node identity must contain an ASCII letter or digit.", nameof(value));
        return result.ToString();
    }

    private static string Bound(string value) => string.IsNullOrEmpty(value) ? string.Empty : value[..Math.Min(value.Length, value.Length > 128 && char.IsHighSurrogate(value[127]) ? 127 : 128)];

    private static DateTimeOffset GetProcessStartedUtc()
    {
        using var process = Process.GetCurrentProcess();
        return new(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
    }
}
