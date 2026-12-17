// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Modules.Dashboard.Pages;

using BridgingIT.DevKit.Common;

/// <summary>Describes a selected module and the two directions of its registered dependencies.</summary>
/// <example><code>var consumers = row.Consumed;</code></example>
public sealed record ModuleRow(
    IModule Module, string Registration, IReadOnlyList<ModuleContractInfo> Provided, IReadOnlyList<ModuleContractInfo> Consumed);

/// <summary>Contains the catalog and filtered selection for a read-only dashboard request.</summary>
/// <example><code>var selected = model.Selection;</code></example>
public sealed record ModulesDashboardViewModel(
    string Path,
    bool ShowContracts,
    string Selection,
    IReadOnlyList<ModuleRow> Rows,
    IReadOnlyList<ModuleContractInfo> Matches,
    bool HasUnknown,
    bool HasContracts,
    string Error)
{
    /// <summary>Identifies the delivery mechanism for each contract under the shared Push filter.</summary>
    /// <example><code>var label = ModulesDashboardViewModel.ContractLabel(contract);</code></example>
    public static string ContractLabel(ModuleContractInfo contract) => contract.Kind switch
    {
        ModuleContractKind.Push when typeof(IQueueMessage).IsAssignableFrom(contract.ContractType) => "Push · Queue",
        ModuleContractKind.Push when typeof(IMessage).IsAssignableFrom(contract.ContractType) => "Push · Message",
        ModuleContractKind.Push => "Push · Notification",
        _ => contract.Kind.ToString()
    };

    /// <summary>Uses the qualified type name so equal short names have distinct links.</summary>
    /// <example><code>var url = model.ContractUrl(contract);</code></example>
    public string ContractUrl(ModuleContractInfo contract)
        => this.Path + "/contracts?contract=" + Uri.EscapeDataString(contract.ContractType.AssemblyQualifiedName);

    /// <summary>Links back to a known module on the Overview tab.</summary>
    /// <example><code>var url = model.ModuleUrl(contract.Provider);</code></example>
    public string ModuleUrl(IModule module) => this.Path + "?module=" + Uri.EscapeDataString(module.Name);
}
