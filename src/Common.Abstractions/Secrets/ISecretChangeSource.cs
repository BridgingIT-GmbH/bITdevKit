// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Signals when local secret consumers can refresh their credentials.</summary>
/// <example><code>source.Changed += ScheduleRefresh;</code></example>
public interface ISecretChangeSource
{
    /// <summary>Signals a committed change by name after the local cache has been invalidated.</summary>
    /// <example><code>source.Changed += name => queue.Enqueue(name);</code></example>
    event Action<string> Changed;

    /// <summary>Signals that deferred initialization and initial configuration publication have finished.</summary>
    /// <example><code>source.Ready += RetryPending;</code></example>
    event Action Ready;
}
