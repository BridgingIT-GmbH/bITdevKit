// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Enables operations independently for each feature on the shared Integrations page.</summary>
/// <example><code>certificates.WithDashboard(d => d.AllowOperations().WithOperationsPolicy("Manage"));</code></example>
public sealed class IntegrationDashboardOptions
{
    /// <summary>Indicates whether explicit operations were requested.</summary>
    /// <example><code>var configured = options.OperationsEnabled;</code></example>
    public bool OperationsEnabled { get; private set; }

    /// <summary>Gets the operations policy required for this feature.</summary>
    /// <example><code>var configured = options.Policy;</code></example>
    public string Policy { get; private set; }

    /// <summary>Opts this feature into operations. A named policy is also required.</summary>
    /// <example><code>options.AllowOperations();</code></example>
    public IntegrationDashboardOptions AllowOperations(bool enabled = true)
    {
        this.OperationsEnabled = enabled;
        return this;
    }

    /// <summary>Requires the named policy in addition to dashboard access and authentication.</summary>
    /// <example><code>options.WithOperationsPolicy("Manage");</code></example>
    public IntegrationDashboardOptions WithOperationsPolicy(string policy)
    {
        this.Policy = policy;
        return this;
    }
}

/// <summary>Restricts secret metadata and configures the policy for explicit management requests.</summary>
/// <example><code>secrets.WithDashboard(d => d.WithManagementPolicy("ManageSecrets"));</code></example>
public sealed class SecretsDashboardOptions
{
    /// <summary>Gets the optional additional policy for reading secret metadata.</summary>
    /// <example><code>var configured = options.ReadPolicy;</code></example>
    public string ReadPolicy { get; private set; }

    /// <summary>Gets the policy for explicit secret operations.</summary>
    /// <example><code>var configured = options.ManagementPolicy;</code></example>
    public string ManagementPolicy { get; private set; }

    /// <summary>Adds a metadata access requirement to the dashboard group's policy.</summary>
    /// <example><code>options.WithReadPolicy("ReadSecrets");</code></example>
    public SecretsDashboardOptions WithReadPolicy(string policy)
    {
        this.ReadPolicy = policy;
        return this;
    }

    /// <summary>Requires the named policy for display, cache actions and writes. The store write switch still applies.</summary>
    /// <example><code>options.WithManagementPolicy("ManageSecrets");</code></example>
    public SecretsDashboardOptions WithManagementPolicy(string policy)
    {
        this.ManagementPolicy = policy;
        return this;
    }
}

/// <summary>Records a feature's explicit dashboard registration independently of runtime availability.</summary>
/// <example><code>var enabled = registrations.Any(r => r.Feature == "secrets");</code></example>
public sealed record IntegrationDashboardRegistration(string Feature, string OperationsPolicy, string ReadPolicy = null)
{
    internal static bool Enabled(IEnumerable<IntegrationDashboardRegistration> registrations, DashboardEndpointsOptions options, string page) =>
        options.Enabled && !options.DisabledPageKeys.Contains(page) &&
        registrations.Any(r => (r.Feature == "secrets") == (page == "secrets"));

    internal static async Task<bool> CanReadSecretsAsync(HttpContext http)
    {
        var registrations = http.RequestServices.GetServices<IntegrationDashboardRegistration>().ToArray();
        if (!Enabled(registrations, http.RequestServices.GetRequiredService<DashboardEndpointsOptions>(), "secrets"))
        {
            return false;
        }

        foreach (var registration in registrations.Where(r => r.Feature == "secrets" && !string.IsNullOrWhiteSpace(r.ReadPolicy)))
        {
            if (!await AuthorizedAsync(http, registration.ReadPolicy))
            {
                return false;
            }
        }

        return true;
    }

    internal static async Task<bool> CanManageAsync(HttpContext http, string feature)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var policies = http.RequestServices.GetServices<IntegrationDashboardRegistration>()
            .Where(r => r.Feature == feature && !string.IsNullOrWhiteSpace(r.OperationsPolicy))
            .Select(r => r.OperationsPolicy).Distinct().ToArray();
        foreach (var policy in policies)
        {
            if (!await AuthorizedAsync(http, policy))
            {
                return false;
            }
        }

        return policies.Length > 0;
    }

    private static async Task<bool> AuthorizedAsync(HttpContext http, string name)
    {
        var authorization = http.RequestServices.GetService<IAuthorizationService>();
        var policies = http.RequestServices.GetService<IAuthorizationPolicyProvider>();
        if (authorization is null || policies is null || await policies.GetPolicyAsync(name) is not { } policy)
        {
            return false;
        }

        return (await authorization.AuthorizeAsync(http.User, http, policy)).Succeeded;
    }
}
