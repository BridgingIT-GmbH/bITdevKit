// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Describes measurements a provider can supply without fallback scans.</summary>
/// <example><code>var snapshot = new StorageUsageCapabilities();</code></example>
public sealed record StorageUsageCapabilities
{
    /// <summary>Gets whether catalog item estimates are available.</summary>
    /// <example><code>var value = snapshot.SupportsItemCount;</code></example>
    public bool SupportsItemCount { get; init; }

    /// <summary>Gets whether feature allocation metadata is available.</summary>
    /// <example><code>var value = snapshot.SupportsPhysicalSize;</code></example>
    public bool SupportsPhysicalSize { get; init; }

    /// <summary>Gets whether scoped metadata sampling has passed its proof and runtime policy.</summary>
    /// <example><code>var value = snapshot.SupportsSampling;</code></example>
    public bool SupportsSampling { get; init; }

    /// <summary>Gets a provider profile without usage collection support.</summary>
    /// <example><code>var profile = StorageUsageCapabilities.Unsupported;</code></example>
    public static StorageUsageCapabilities Unsupported => new();

    /// <summary>Gets whether at least one measurement capability is supported.</summary>
    /// <example><code>var supported = snapshot.IsSupported;</code></example>
    public bool IsSupported => this.SupportsItemCount || this.SupportsPhysicalSize || this.SupportsSampling;
}
