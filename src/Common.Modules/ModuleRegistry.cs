// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Stores the modules selected for one application host in deterministic lifecycle order.
/// </summary>
/// <remarks>
///     Register one instance per service collection. Modules are ordered by priority, name, and concrete type.
/// </remarks>
/// <example>
/// <code>
/// var registry = new ModuleRegistry();
/// registry.Add(new CustomerModule());
/// services.AddSingleton(registry);
/// </code>
/// </example>
public sealed class ModuleRegistry : IModuleRegistry
{
    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    private readonly List<IModule> modules = [];
    private readonly ReadOnlyCollection<IModule> readOnlyModules;
    private readonly HashSet<Type> registeredModuleTypes = [];
    private readonly List<ServiceDescriptor> moduleServiceDescriptors = [];
    private IModule registeringModule;
    private bool infrastructureRegistered;
    private readonly Dictionary<Type, (ModuleContractInfo Info, ServiceDescriptor Descriptor)> contracts = [];
    private Lazy<IReadOnlyList<ModuleContractInfo>> snapshot;

    /// <summary>
    ///     Initializes an empty module registry.
    /// </summary>
    public ModuleRegistry()
    {
        this.readOnlyModules = this.modules.AsReadOnly();
    }

    /// <inheritdoc />
    public IReadOnlyList<IModule> Modules => this.readOnlyModules;

    /// <inheritdoc/>
    public IReadOnlyList<ModuleContractInfo> Contracts => this.snapshot?.Value ??
        this.contracts.Values.Select(entry => entry.Info).ToList().AsReadOnly();

    /// <summary>Captures the registered modules and contracts for one host.</summary>
    /// <param name="services">The service collection whose registrations identify direct consumers.</param>
    /// <param name="provider">The host provider that resolves module accessors when contracts are first read.</param>
    /// <returns>A separate registry that computes and caches the host's contract consumers on first access.</returns>
    /// <example><code>var hostRegistry = registry.CreateHostRegistry(services, provider);</code></example>
    public ModuleRegistry CreateHostRegistry(IServiceCollection services, IServiceProvider provider)
    {
        var host = new ModuleRegistry();
        host.modules.AddRange(this.modules);
        host.registeredModuleTypes.UnionWith(this.registeredModuleTypes);
        host.infrastructureRegistered = this.infrastructureRegistered;
        if (this.contracts.Count > 0)
        {
            var registrations = services.ToArray();
            var provided = this.contracts.Values.Select(entry => entry.Info).ToArray();
            // Accessors may depend on the registry. Resolve them only after its construction.
            host.snapshot = new(() => ModuleContractConsumerDiscovery.Build(
                provided, registrations, provider.GetServices<IModuleContextAccessor>()));
        }

        return host;
    }

    /// <summary>Runs a module's registration callback with that module as the default contract owner.</summary>
    /// <param name="module">The selected module whose services should be registered.</param>
    /// <param name="context">The service collection, configuration and hosting environment supplied to the callback.</param>
    /// <remarks>The previous owner is restored when the callback returns or throws.</remarks>
    /// <example><code>registry.RegisterServices(customerModule, context);</code></example>
    public void RegisterServices(IModule module, ModuleBuilderContext context)
    {
        var previous = this.registeringModule;
        this.registeringModule = module;
        try
        {
            module.Register(context.Services, context.Configuration, context.Environment);
        }
        finally
        {
            this.registeringModule = previous;
        }
    }

    /// <summary>Records a module's public contracts and registers its Pull implementations as scoped services.</summary>
    /// <param name="services">The service collection to receive the Pull registrations.</param>
    /// <param name="module">The selected module instance, or <see langword="null"/> to use the module currently registering services.</param>
    /// <param name="contractsMarker">A type in the assembly that defines the public contracts.</param>
    /// <param name="applicationMarker">A type in the assembly that implements the Pull interfaces.</param>
    /// <remarks>Repeating the same registration has no effect. Configure Notifier handlers and broker subscriptions separately.</remarks>
    /// <exception cref="InvalidOperationException">
    /// The owner is missing or unregistered, a Pull interface lacks a unique implementation,
    /// or an existing contract has a different owner or implementation.
    /// </exception>
    /// <example><code>registry.RegisterContracts(services, customerModule, typeof(ICustomerContract), typeof(CustomerContract));</code></example>
    public void RegisterContracts(IServiceCollection services, IModule module, Type contractsMarker, Type applicationMarker)
    {
        module ??= this.registeringModule ?? throw new InvalidOperationException(
            "Call AddModuleContracts inside IModule.Register or pass the registered module explicitly.");
        if (!ReferenceEquals(this.Find(module.GetType()), module))
        {
            throw new InvalidOperationException($"Register contracts from the selected '{module.Name}' module instance.");
        }

        var pending = new List<ModuleContractInfo>();
        foreach (var contract in ModuleContractDiscovery.Discover(module, contractsMarker.Assembly, applicationMarker.Assembly))
        {
            if (!this.contracts.TryGetValue(contract.ContractType, out var existing))
            {
                pending.Add(contract);
            }
            else if (!ReferenceEquals(existing.Info.Provider, module) || existing.Info.ImplementationType != contract.ImplementationType)
            {
                throw new InvalidOperationException(
                    $"Contract '{contract.ContractType.FullName}' already belongs to '{existing.Info.Provider.Name}' " +
                    $"({existing.Info.ImplementationType}). Conflicting registration by '{module.Name}' ({contract.ImplementationType}).");
            }
        }

        foreach (var contract in pending)
        {
            ServiceDescriptor descriptor = null;
            if (contract.Kind == ModuleContractKind.Pull)
            {
                descriptor = ServiceDescriptor.Scoped(contract.ContractType, contract.ImplementationType);
                services.Add(descriptor);
            }

            this.contracts.Add(contract.ContractType, (contract, descriptor));
        }
    }

    /// <summary>Removes the contracts owned by a module and the scoped registrations added for its Pull interfaces.</summary>
    /// <param name="module">The same module instance that provided the contracts.</param>
    /// <param name="services">The service collection used for contract registration.</param>
    /// <remarks>The module, notification handlers, message subscriptions and queue subscriptions remain registered.</remarks>
    /// <example><code>registry.RemoveContracts(customerModule, services);</code></example>
    public void RemoveContracts(IModule module, IServiceCollection services)
    {
        foreach (var entry in this.contracts.Values.Where(c => ReferenceEquals(c.Info.Provider, module)).ToArray())
        {
            if (entry.Descriptor is not null)
            {
                services.Remove(entry.Descriptor);
            }

            this.contracts.Remove(entry.Info.ContractType);
        }
    }

    /// <summary>
    ///     Finds the registered module whose concrete type exactly matches the specified type.
    /// </summary>
    /// <param name="moduleType">The concrete module type to find.</param>
    /// <returns>The registered module, or <see langword="null" /> when the type is not registered.</returns>
    public IModule Find(Type moduleType)
    {
        return this.modules.FirstOrDefault(module => module.GetType() == moduleType);
    }

    /// <summary>
    ///     Adds a module and keeps the registry in deterministic lifecycle order.
    /// </summary>
    /// <param name="module">The module instance to add.</param>
    /// <returns>The selected module and whether it was newly added.</returns>
    public (IModule Module, bool Added) Add(IModule module)
    {
        ArgumentNullException.ThrowIfNull(module);

        var moduleType = module.GetType();
        var existingByType = this.Find(moduleType);
        if (existingByType is not null)
        {
            if (!ReferenceEquals(existingByType, module))
            {
                throw new InvalidOperationException(
                    $"Module type '{moduleType.FullName}' is already registered with a different instance. " +
                    "Use the original instance or create a separate host.");
            }

            return (existingByType, false);
        }

        if (string.IsNullOrWhiteSpace(module.Name))
        {
            throw new InvalidOperationException($"Module type '{moduleType.FullName}' must provide a non-empty name.");
        }

        var existingByName = this.modules.FirstOrDefault(existing => NameComparer.Equals(existing.Name, module.Name));
        if (existingByName is not null)
        {
            throw new InvalidOperationException(
                $"Module name '{module.Name}' is already used by module type '{existingByName.GetType().FullName}'. " +
                $"Module type '{moduleType.FullName}' cannot use the same name. Module names are compared using " +
                "ordinal-ignore-case comparison.");
        }

        this.modules.Add(module);
        this.modules.Sort(CompareModules);

        return (module, true);
    }

    /// <summary>
    ///     Determines whether the module's registration callback completed for this registry.
    /// </summary>
    /// <param name="moduleType">The concrete module type to check.</param>
    /// <returns><see langword="true" /> when registration completed; otherwise, <see langword="false" />.</returns>
    public bool IsRegistered(Type moduleType)
    {
        return this.registeredModuleTypes.Contains(moduleType);
    }

    /// <summary>
    ///     Marks a module type as successfully registered.
    /// </summary>
    /// <param name="moduleType">The concrete module type whose registration completed.</param>
    public void MarkRegistered(Type moduleType)
    {
        this.registeredModuleTypes.Add(moduleType);
    }

    /// <summary>
    ///     Removes a module after an unsuccessful registration attempt.
    /// </summary>
    /// <param name="module">The module to remove.</param>
    public void Remove(IModule module)
    {
        this.modules.Remove(module);
        this.registeredModuleTypes.Remove(module.GetType());
    }

    /// <summary>
    ///     Synchronizes the ordered module instances registered in the service collection.
    /// </summary>
    /// <param name="services">The service collection that owns this registry.</param>
    public void SynchronizeModuleServices(IServiceCollection services)
    {
        foreach (var descriptor in this.moduleServiceDescriptors)
        {
            services.Remove(descriptor);
        }

        this.moduleServiceDescriptors.Clear();

        foreach (var module in this.modules)
        {
            var descriptor = ServiceDescriptor.Singleton(typeof(IModule), module);
            services.Add(descriptor);
            this.moduleServiceDescriptors.Add(descriptor);
        }
    }

    /// <summary>
    ///     Marks registry infrastructure as registered exactly once.
    /// </summary>
    /// <returns><see langword="true" /> on the first call; otherwise, <see langword="false" />.</returns>
    public bool TryRegisterInfrastructure()
    {
        if (this.infrastructureRegistered)
        {
            return false;
        }

        this.infrastructureRegistered = true;
        return true;
    }

    private static int CompareModules(IModule left, IModule right)
    {
        var priorityComparison = left.Priority.CompareTo(right.Priority);
        if (priorityComparison != 0)
        {
            return priorityComparison;
        }

        var nameComparison = NameComparer.Compare(left.Name, right.Name);
        if (nameComparison != 0)
        {
            return nameComparison;
        }

        return StringComparer.Ordinal.Compare(left.GetType().FullName, right.GetType().FullName);
    }
}
