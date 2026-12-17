// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies a direct constructor dependency, notification handler, message subscriber or queue handler.</summary>
/// <param name="Module">Owning module, or null if no configured accessor recognized the type.</param>
/// <param name="ConsumerType">Registered implementation that uses the contract.</param>
/// <example><code>var types = contract.Consumers.Select(c => c.ConsumerType);</code></example>
public sealed record ModuleContractConsumerInfo(IModule Module, Type ConsumerType);
