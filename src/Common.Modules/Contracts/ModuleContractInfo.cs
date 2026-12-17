// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Describes a module's public type, its provider, and its directly registered consumers.</summary>
/// <param name="ContractType">Public interface, notification, broker message or queue message type.</param>
/// <param name="Kind">The direction of communication, Pull or Push.</param>
/// <param name="Provider">Module that declared this contract.</param>
/// <param name="ImplementationType">Discovered implementation for a lookup, or null for a Push contract.</param>
/// <param name="Consumers">Direct dependencies visible in service registrations.</param>
/// <example><code>var exposed = registry.Contracts.Where(c => c.Provider == module);</code></example>
public sealed record ModuleContractInfo(
    Type ContractType,
    ModuleContractKind Kind,
    IModule Provider,
    Type ImplementationType,
    IReadOnlyList<ModuleContractConsumerInfo> Consumers);
