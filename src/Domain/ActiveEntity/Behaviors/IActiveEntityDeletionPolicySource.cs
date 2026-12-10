// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain;

/// <summary>Exposes the deletion policy selected by an ActiveEntity behavior.</summary>
/// <example><code>var policy = ((IActiveEntityDeletionPolicySource)behavior).DeletionPolicy;</code></example>
public interface IActiveEntityDeletionPolicySource
{
    /// <summary>Gets the policy to use for this behavior's entity operations.</summary>
    /// <example><code>var mode = source.DeletionPolicy.Kind;</code></example>
    ActiveEntityDeletionPolicy DeletionPolicy { get; }
}
