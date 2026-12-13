// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Configures shared node identity before features start.</summary>
/// <example><code>services.AddNodeIdentity(section, o => o.NodeId("worker_a"));</code></example>
public sealed class NodeIdentityOptions
{
    private readonly Dictionary<string, string> explicitValues = new(StringComparer.Ordinal);
    private string nodeId;
    private string displayName;
    private string applicationVersion;
    private bool frozen;

    /// <summary>Gets or sets the logical node override, otherwise the machine name is used.</summary>
    /// <example><code>options.NodeId = "worker_a";</code></example>
    public string NodeId { get => this.nodeId; set { this.EnsureMutable(); this.nodeId = value; } }

    /// <summary>Gets or sets a bounded display label, otherwise the original host name is used.</summary>
    /// <example><code>options.DisplayName = "Orders worker";</code></example>
    public string DisplayName { get => this.displayName; set { this.EnsureMutable(); this.displayName = value; } }

    /// <summary>Gets or sets the version override, otherwise entry-assembly metadata is used.</summary>
    /// <example><code>options.ApplicationVersion = "2.1.0";</code></example>
    public string ApplicationVersion { get => this.applicationVersion; set { this.EnsureMutable(); this.applicationVersion = value; } }

    /// <summary>Records a fluent value so later default registration cannot overwrite it.</summary>
    /// <example><code>options.SetExplicit(nameof(NodeId), "worker_a");</code></example>
    public void SetExplicit(string key, string value)
    {
        this.EnsureMutable();
        this.explicitValues[key] = value;
        this.ApplyExplicit();
    }

    /// <summary>Reapplies explicit fluent values after a configuration overlay.</summary>
    /// <example><code>options.ApplyExplicit();</code></example>
    public void ApplyExplicit()
    {
        foreach (var (key, value) in this.explicitValues)
        {
            switch (key)
            {
                case nameof(this.NodeId): this.NodeId = value; break;
                case nameof(this.DisplayName): this.DisplayName = value; break;
                case nameof(this.ApplicationVersion): this.ApplicationVersion = value; break;
                default: throw new ArgumentException("Unknown node identity option.", nameof(key));
            }
        }
    }

    /// <summary>Validates identity and prevents changes after its first resolution.</summary>
    /// <example><code>options.Freeze();</code></example>
    public void Freeze()
    {
        _ = NodeIdentityProvider.Normalize(this.NodeId ?? Environment.MachineName);
        this.frozen = true;
    }

    private void EnsureMutable()
    {
        if (this.frozen) throw new InvalidOperationException("Node identity configuration is frozen.");
    }
}
