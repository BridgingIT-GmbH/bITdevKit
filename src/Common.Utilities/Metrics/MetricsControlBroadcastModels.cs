// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>Marks a typed command as belonging to Metrics's Broadcast integration.</summary>
/// <example><code>IMetricsControlBroadcast command = new MetricsControlBroadcast(MetricsActivity.All, false);</code></example>
public interface IMetricsControlBroadcast;

/// <summary>Contains Metrics's immutable target set for one control operation.</summary>
/// <remarks>
/// This is a Metrics coordination model. The standalone Broadcast service remains unaware of
/// fixed Metrics participants and continues to publish against its normal registry snapshot.
/// </remarks>
/// <example><code>var count = snapshot.TargetCount;</code></example>
public sealed record MetricsControlBroadcastTargetSnapshot
{
    /// <summary>Creates a fixed target snapshot from active Broadcast registrations.</summary>
    /// <param name="targetScopes">The normalized target scopes.</param>
    /// <param name="targets">The active registrations selected for this operation.</param>
    /// <param name="senderNodeIdentity">The initiating Broadcast node identity.</param>
    /// <example><code>var snapshot = new MetricsControlBroadcastTargetSnapshot(["MyApp"], registrations, "node-a");</code></example>
    public MetricsControlBroadcastTargetSnapshot(
        IEnumerable<string> targetScopes,
        IEnumerable<BroadcastNodeRegistration> targets,
        string senderNodeIdentity
    )
    {
        this.TargetScopes = Array.AsReadOnly((targetScopes ?? []).ToArray());
        this.Targets = Array.AsReadOnly(
            (targets ?? [])
                .GroupBy(target => target.NodeIdentity, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                    group.First() with
                    {
                        Scopes = Array.AsReadOnly(group.First().Scopes?.ToArray() ?? []),
                    }
                )
                .ToArray()
        );
        this.SenderNodeIdentity = senderNodeIdentity;
    }

    /// <summary>Gets the normalized Broadcast scopes.</summary>
    /// <example><code>var scopes = snapshot.TargetScopes;</code></example>
    public IReadOnlyCollection<string> TargetScopes { get; }

    /// <summary>Gets the fixed active registrations selected by Metrics.</summary>
    /// <example><code>var targets = snapshot.Targets;</code></example>
    public IReadOnlyList<BroadcastNodeRegistration> Targets { get; }

    /// <summary>Gets the initiating Broadcast node identity.</summary>
    /// <example><code>var sender = snapshot.SenderNodeIdentity;</code></example>
    public string SenderNodeIdentity { get; }

    /// <summary>Gets the target count.</summary>
    /// <example><code>var count = snapshot.TargetCount;</code></example>
    public int TargetCount => this.Targets.Count;
}

/// <summary>Applies a transient application-wide override or clears local caches after a durable fence.</summary>
/// <param name="Activity">The activities affected by a switch.</param>
/// <param name="Enabled">The global override, or null for a clear notification.</param>
/// <param name="Generation">The committed clear generation, or zero for a switch.</param>
/// <example><code>var command = new MetricsControlBroadcast(MetricsActivity.All, false);</code></example>
public sealed record MetricsControlBroadcast(MetricsActivity Activity, bool? Enabled, long Generation = 0) : IMetricsControlBroadcast;
