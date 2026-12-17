// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies how a public contract is consumed.</summary>
/// <example><code>var reads = registry.Contracts.Where(c => c.Kind == ModuleContractKind.Pull);</code></example>
public enum ModuleContractKind
{
    /// <summary>A service interface resolved through dependency injection.</summary>
    Pull,

    /// <summary>A public notification, broker message or queue message consumed by registered handlers.</summary>
    Push
}
