// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.Azure;

using System.Runtime.CompilerServices;
using BridgingIT.DevKit.Common;
using global::Azure.Core;
using global::Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Selects one application identity and reuses its credential for the lifetime of the registration.</summary>
/// <example><code>var identity = new AzureCredentialOptions().WithManagedIdentity(clientId);</code></example>
public class AzureCredentialOptions
{
    private static readonly ConditionalWeakTable<object, string> InstanceIds = new();
    private readonly Lock gate = new();
    private readonly Selection configured;
    private Selection selected;
    private bool conflict;
    private Result<TokenCredential>? resolved;

    /// <summary>Reads Identity, ClientId and CredentialName. Explicit builder choices take precedence.</summary>
    /// <example><code>var identity = new AzureCredentialOptions(configuration.GetSection("Vault"));</code></example>
    public AzureCredentialOptions(IConfiguration configuration = null)
    {
        var kind = configuration?["Identity"] ?? configuration?["Source"];
        var clientId = configuration?["ClientId"];
        this.configured = kind?.ToUpperInvariant() switch
        {
            null or "AZUREKEYVAULT" or "MANAGEDIDENTITY" => new("ManagedIdentity", clientId),
            "WORKLOADIDENTITY" => new("WorkloadIdentity"),
            "AZURECREDENTIAL" => new("AzureCredential", configuration["CredentialName"]),
            _ => new("Invalid")
        };
    }

    /// <summary>Uses the system-assigned managed identity.</summary>
    /// <example><code>options.WithManagedIdentity();</code></example>
    public AzureCredentialOptions WithManagedIdentity() => this.Select(new("ManagedIdentity"));

    /// <summary>Uses the user-assigned managed identity identified by its client ID.</summary>
    /// <example><code>options.WithManagedIdentity(clientId);</code></example>
    public AzureCredentialOptions WithManagedIdentity(string clientId) => this.Select(new("ManagedIdentity", clientId ?? ""));

    /// <summary>Uses the federated workload identity configured by the host.</summary>
    /// <example><code>options.WithWorkloadIdentity();</code></example>
    public AzureCredentialOptions WithWorkloadIdentity() => this.Select(new("WorkloadIdentity"));

    /// <summary>Uses the given non-interactive application credential exclusively.</summary>
    /// <example><code>options.WithAzureCredential(credential);</code></example>
    public AzureCredentialOptions WithAzureCredential(TokenCredential credential) =>
        this.Select(credential is null ? new("Invalid") : new("AzureCredential", Credential: credential));

    /// <summary>Resolves the chosen identity once. Configured AzureCredential names identify host singletons.</summary>
    /// <example><code>var result = options.Resolve(services);</code></example>
    public Result<TokenCredential> Resolve(IServiceProvider services = null)
    {
        lock (this.gate)
        {
            return this.resolved ??= this.Create(services);
        }
    }

    /// <summary>Creates a managed identity credential for the selected client, or the system if omitted.</summary>
    /// <example><code>var credential = base.CreateManagedIdentity(clientId);</code></example>
    protected virtual TokenCredential CreateManagedIdentity(string clientId) =>
        new ManagedIdentityCredential(clientId == null ? ManagedIdentityId.SystemAssigned : ManagedIdentityId.FromUserAssignedClientId(clientId));

    /// <summary>Creates a credential from the host's federation settings.</summary>
    /// <example><code>var credential = base.CreateWorkloadIdentity();</code></example>
    protected virtual TokenCredential CreateWorkloadIdentity() => new WorkloadIdentityCredential();

    internal string GetKind() => (this.selected ?? this.configured).Kind;

    internal string GetIdentity()
    {
        var choice = this.selected ?? this.configured;
        return $"{choice.Kind}:{choice.Id}:{GetInstanceId(choice.Credential)}:{this.conflict}";
    }

    // Distinguish host objects without relying on a potentially colliding hash or their diagnostic text.
    internal static string GetInstanceId(object instance) =>
        instance == null ? null : InstanceIds.GetValue(instance, static _ => Guid.NewGuid().ToString("N"));

    internal static bool IsValidVault(Uri uri) => uri is { IsAbsoluteUri: true, Scheme: "https", AbsolutePath: "/", Query: "", Fragment: "", UserInfo: "" };

    internal static bool IsValidName(string name) =>
        name is { Length: > 0 and <= 127 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private AzureCredentialOptions Select(Selection choice)
    {
        this.conflict |= this.selected != null && this.selected != choice;
        this.selected = choice;
        return this;
    }

    private Result<TokenCredential> Create(IServiceProvider services)
    {
        try
        {
            var choice = this.selected ?? this.configured;
            var credential = this.conflict || (choice.Id != null && string.IsNullOrWhiteSpace(choice.Id)) ? null : choice.Kind switch
            {
                "ManagedIdentity" => this.CreateManagedIdentity(choice.Id),
                "WorkloadIdentity" => this.CreateWorkloadIdentity(),
                "AzureCredential" => choice.Credential ?? (choice.Id == null
                    ? services?.GetService<TokenCredential>()
                    : services?.GetKeyedService<TokenCredential>(choice.Id)),
                _ => null
            };

            if (credential is not (null or ChainedTokenCredential or DefaultAzureCredential or InteractiveBrowserCredential or DeviceCodeCredential))
            {
                return Result<TokenCredential>.Success(credential);
            }
        }
        catch (Exception)
        {
            // SDK setup and host factories can include sensitive settings in their exceptions.
        }

        return Result<TokenCredential>.Failure(new IntegrationError("ConfigurationError", "Azure identity unavailable.", "Azure", "Resolve"));
    }

    private sealed record Selection(string Kind, string Id = null, TokenCredential Credential = null);
}
