// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>
/// Configures the shared devkit metrics feature.
/// </summary>
/// <example><code>var options = new MetricsOptions { Enabled = true };</code></example>
public class MetricsOptions
{
    /// <summary>
    /// Gets or sets the initial collection state; runtime controls can enable or pause collection later.
    /// </summary>
    /// <example><code>var enabled = options.Enabled;</code></example>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether metrics endpoints should be registered.
    /// </summary>
    /// <example><code>var endpoints = options.EndpointsEnabled;</code></example>
    public bool EndpointsEnabled { get; set; }

    private int? explicitMultiplier;
    private int configuredMultiplier = 2;

    /// <summary>Gets or sets the number of expected intervals allowed before a scheduled group becomes stale.</summary>
    /// <example><code>var options = new MetricsOptions { StaleIntervalMultiplier = 3 };</code></example>
    public int StaleIntervalMultiplier
    {
        get => this.explicitMultiplier ?? this.configuredMultiplier;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            this.explicitMultiplier = value;
        }
    }

    /// <summary>Applies the configuration default while preserving an explicit code override.</summary>
    /// <example><code>options.ConfigureStaleIntervalMultiplier(3);</code></example>
    public void ConfigureStaleIntervalMultiplier(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
        this.configuredMultiplier = value;
    }
}
