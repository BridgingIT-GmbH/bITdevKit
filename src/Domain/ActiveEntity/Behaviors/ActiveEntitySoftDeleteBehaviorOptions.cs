// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain;

/// <summary>Configures standalone marker-based deletion without audit state.</summary>
/// <example><code>var options = new ActiveEntitySoftDeleteBehaviorOptions { ExcludeDeleted = false };</code></example>
public sealed class ActiveEntitySoftDeleteBehaviorOptions
{
    /// <summary>Gets or sets whether deletion retains the entity. Defaults to true.</summary>
    /// <example><code>options.SoftDeleteEnabled = false;</code></example>
    public bool SoftDeleteEnabled { get; set; } = true;

    /// <summary>Gets or sets whether ordinary reads hide retained rows. Defaults to true.</summary>
    /// <example><code>options.ExcludeDeleted = false;</code></example>
    public bool ExcludeDeleted { get; set; } = true;
}
