// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Reflection;

/// <summary>Identifies public contracts using only the two assemblies selected by a module.</summary>
/// <example><code>services.AddModuleContracts&lt;ICustomerContract, CustomerContract&gt;(this);</code></example>
public static class ModuleContractDiscovery
{
    /// <summary>Finds public Pull interfaces, notifications, broker messages and queue messages without registering services.</summary>
    /// <param name="owner">The module that provides the discovered contracts.</param>
    /// <param name="contracts">The assembly containing the module's public Pull and Push contracts.</param>
    /// <param name="application">The assembly to search for a concrete implementation of each Pull interface.</param>
    /// <returns>A lazy sequence of closed contract types with their provider and any Pull implementation. Consumer lists start empty.</returns>
    /// <exception cref="InvalidOperationException">During enumeration, a Pull interface has no implementation or has more than one.</exception>
    /// <example>
    /// <code>
    /// var contracts = ModuleContractDiscovery.Discover(
    ///     customerModule, typeof(ICustomerContract).Assembly, typeof(CustomerContract).Assembly).ToArray();
    /// </code>
    /// </example>
    public static IEnumerable<ModuleContractInfo> Discover(IModule owner, Assembly contracts, Assembly application)
    {
        Type[] implementations = null;
        foreach (var type in contracts.GetExportedTypes().Where(t => !t.ContainsGenericParameters))
        {
            if (type.IsInterface && type != typeof(IModuleContract) && typeof(IModuleContract).IsAssignableFrom(type))
            {
                implementations ??= application.GetTypes()
                    .Where(t => t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters).ToArray();
                var matches = implementations.Where(type.IsAssignableFrom).ToArray();
                if (matches.Length != 1)
                {
                    var candidates = string.Join(", ", matches.Select(t => t.FullName));
                    throw new InvalidOperationException(
                        $"Module '{owner.Name}' requires one implementation of '{type.FullName}' in '{application.FullName}'. " +
                        $"Found {matches.Length} [{candidates}].");
                }

                yield return new(type, ModuleContractKind.Pull, owner, matches[0], []);
            }
            else if (type.IsClass && !type.IsAbstract &&
                (typeof(INotification).IsAssignableFrom(type) || typeof(IMessage).IsAssignableFrom(type) ||
                 typeof(IQueueMessage).IsAssignableFrom(type)))
            {
                yield return new(type, ModuleContractKind.Push, owner, null, []);
            }
        }
    }
}
