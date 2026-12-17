// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Projects service descriptors into a read-only graph without activating application services.</summary>
/// <example><code>var dependencies = registry.Contracts.SelectMany(c => c.Consumers);</code></example>
public static class ModuleContractConsumerDiscovery
{
    /// <summary>Finds direct Pull dependencies in public constructors and Push consumers in notification, messaging and queueing registrations.</summary>
    /// <param name="contracts">The discovered contracts, with one entry per contract type.</param>
    /// <param name="descriptors">Service registrations to inspect. Factories and open generic implementations are skipped.</param>
    /// <param name="accessors">Accessors that identify the module owning each consumer type.</param>
    /// <returns>Read-only copies of the contracts with distinct consumers ordered by type name. A consumer's module is null when no accessor recognizes it.</returns>
    /// <exception cref="ArgumentException">Multiple entries describe the same contract type.</exception>
    /// <example>
    /// <code>
    /// var graph = ModuleContractConsumerDiscovery.Build(
    ///     contracts, services, provider.GetServices&lt;IModuleContextAccessor&gt;());
    /// </code>
    /// </example>
    public static IReadOnlyList<ModuleContractInfo> Build(
        IEnumerable<ModuleContractInfo> contracts,
        IEnumerable<ServiceDescriptor> descriptors,
        IEnumerable<IModuleContextAccessor> accessors)
    {
        var consumers = contracts.ToDictionary(c => c.ContractType, _ => new HashSet<Type>());
        var inspected = new HashSet<Type>();
        foreach (var descriptor in descriptors)
        {
            // Both brokers scan handler classes even when the host never subscribes them.
            if (!descriptor.IsKeyedService && descriptor.ImplementationInstance is IQueueSubscriptionSource queues)
            {
                foreach (var (message, handler) in queues.Subscriptions)
                {
                    if (consumers.TryGetValue(message, out var subscribers))
                    {
                        subscribers.Add(handler);
                    }
                }

                continue;
            }

            if (!descriptor.IsKeyedService && descriptor.ServiceType == typeof(MessageSubscriptionRegistration) &&
                descriptor.ImplementationInstance is MessageSubscriptionRegistration subscription)
            {
                if (consumers.TryGetValue(subscription.MessageType, out var subscribers))
                {
                    subscribers.Add(subscription.HandlerType);
                }

                continue;
            }

            var implementation = descriptor.IsKeyedService
                ? descriptor.KeyedImplementationType ?? descriptor.KeyedImplementationInstance?.GetType()
                : descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType();
            if (implementation is null || implementation.ContainsGenericParameters)
            {
                continue;
            }

            var service = descriptor.ServiceType;
            if (service.IsConstructedGenericType && service.GetGenericTypeDefinition() == typeof(INotificationHandler<>) &&
                consumers.TryGetValue(service.GenericTypeArguments[0], out var handlers))
            {
                handlers.Add(implementation);
            }

            if (!inspected.Add(implementation))
            {
                continue;
            }

            foreach (var parameter in implementation.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                if (parameter.ParameterType.IsInterface && consumers.TryGetValue(parameter.ParameterType, out var users))
                {
                    users.Add(implementation);
                }
            }
        }

        return contracts.Select(contract => contract with
        {
            Consumers = consumers[contract.ContractType].OrderBy(t => t.FullName, StringComparer.Ordinal)
                .Select(t => new ModuleContractConsumerInfo(accessors.Find(t), t)).ToList().AsReadOnly()
        }).ToList().AsReadOnly();
    }
}
