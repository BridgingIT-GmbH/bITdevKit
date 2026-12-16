// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Describes a declared credential consumer for local diagnostics.</summary>
/// <example><code>services.AddSingleton(new SecretConsumer("shipping", "HttpClients", "shipping-api"));</code></example>
public sealed record SecretConsumer(string Key, string Feature, string Name);

/// <summary>Supplies consumers registered through deferred options snapshots.</summary>
/// <example><code>services.AddSingleton&lt;ISecretConsumerSource, RegisteredClients&gt;();</code></example>
public interface ISecretConsumerSource
{
    /// <summary>Enumerates references without contacting any provider.</summary>
    /// <example><code>var registrations = source.GetConsumers();</code></example>
    IEnumerable<SecretConsumer> GetConsumers();
}
