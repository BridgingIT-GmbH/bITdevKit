// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Modules.Dashboard;

using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Pages;
using RazorSlices;
using IResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Projects registration metadata without constructing contract implementations or handlers.</summary>
/// <example><code>var result = ModulesDashboardHandlers.Render(http, path, true, false);</code></example>
public static class ModulesDashboardHandlers
{
    /// <summary>Renders the selected full page or refresh fragment.</summary>
    /// <example><code>return ModulesDashboardHandlers.Render(http, path, false, true);</code></example>
    public static IResult Render(HttpContext http, string path, bool contracts, bool fragment)
    {
        http.Response.Headers.CacheControl = "no-store";
        var model = Read(http.RequestServices.GetService<IModuleRegistry>(), path, contracts, http.Request.Query);
        if (!fragment)
        {
            return Results.RazorSlice<Pages.Index, ModulesDashboardViewModel>(model);
        }

        return contracts
            ? Results.RazorSlice<Contracts, ModulesDashboardViewModel>(model)
            : Results.RazorSlice<Overview, ModulesDashboardViewModel>(model);
    }

    /// <summary>Builds the Modules dashboard model from registration metadata and the current query string.</summary>
    /// <param name="registry">The host registry, or <see langword="null"/> when module information is unavailable.</param>
    /// <param name="path">The base path for module and contract links.</param>
    /// <param name="contracts">Selects the Contracts tab when true and the Overview tab when false.</param>
    /// <param name="query">The selected module or contract and any provider, consumer, kind or name filters.</param>
    /// <returns>Module rows, matching contracts and an error message if the registry or contract information is unavailable.</returns>
    /// <example><code>var model = ModulesDashboardHandlers.Read(registry, path, true, http.Request.Query);</code></example>
    public static ModulesDashboardViewModel Read(IModuleRegistry registry, string path, bool contracts, IQueryCollection query)
    {
        var error = registry is null ? "Module information unavailable" : null;
        IReadOnlyList<ModuleContractInfo> all = [];
        try
        {
            all = registry?.Contracts.DistinctBy(c => c.ContractType)
                .OrderBy(c => c.Provider.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Kind).ThenBy(c => c.ContractType.FullName, StringComparer.Ordinal).ToArray() ?? [];
        }
        catch (Exception)
        {
            error = "Contract information unavailable";
        }

        var rows = registry?.Modules.OrderBy(m => m.Priority).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => new ModuleRow(m,
                registry is ModuleRegistry host ? (host.IsRegistered(m.GetType()) ? "Registered" : "Not registered") : "Unavailable",
                all.Where(c => c.Provider == m).ToArray(),
                all.Where(c => c.Provider != m && c.Consumers.Any(u => u.Module == m)).ToArray())).ToArray() ?? [];
        var provider = query["provider"].ToString();
        var consumer = query["consumer"].ToString();
        var kind = query["kind"].ToString();
        var search = query["q"].ToString().Trim();
        var matches = all.Where(c =>
            (provider.Length == 0 || c.Provider.Name == provider) &&
            (consumer.Length == 0 || c.Consumers.Any(u => (u.Module?.Name ?? "Unknown module") == consumer)) &&
            (kind.Length == 0 || c.Kind.ToString() == kind) &&
            c.ContractType.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        var selected = query[contracts ? "contract" : "module"].ToString();
        return new(path, contracts, selected, rows, matches,
            all.Any(c => c.Consumers.Any(u => u.Module is null)), all.Count != 0, error);
    }
}
