// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.Azure;
using global::Azure.Core;
using Microsoft.Extensions.Configuration;

/// <summary>Connects a named access token to one non-interactive Azure credential.</summary>
/// <example><code>services.AddAccessTokens(tokens =&gt; tokens.Add("shipping", t =&gt; t.WithManagedIdentity().WithScopes(scope)));</code></example>
public static class AzureAccessTokenBuilderExtensions
{
    /// <summary>Binds named Azure sources from AccessTokens. Other sources keep their Common registration.</summary>
    /// <example><code>services.AddAccessTokens(configuration, tokens =&gt; tokens.WithAzureCredentials(configuration));</code></example>
    public static AccessTokensBuilder WithAzureCredentials(this AccessTokensBuilder builder, IConfiguration configuration)
    {
        var section = configuration is IConfigurationSection { Key: "AccessTokens" } settings ? settings : configuration.GetSection("AccessTokens");
        foreach (var registration in section.GetChildren())
        {
            if (registration["Source"]?.ToUpperInvariant() is "MANAGEDIDENTITY" or "WORKLOADIDENTITY" or "AZURECREDENTIAL")
            {
                builder.Add(registration.Key, token => token.WithAzureCredential(registration));
            }
        }

        return builder;
    }

    /// <summary>Selects the system-assigned managed identity.</summary>
    /// <example><code>token.WithManagedIdentity().WithScopes(scope);</code></example>
    public static AccessTokenBuilder WithManagedIdentity(this AccessTokenBuilder builder) =>
        Register(builder, new AzureCredentialOptions().WithManagedIdentity());

    /// <summary>Selects a user-assigned managed identity by its client ID.</summary>
    /// <example><code>token.WithManagedIdentity(clientId).WithScopes(scope);</code></example>
    public static AccessTokenBuilder WithManagedIdentity(this AccessTokenBuilder builder, string clientId) =>
        Register(builder, new AzureCredentialOptions().WithManagedIdentity(clientId));

    /// <summary>Selects the federated identity configured by the host.</summary>
    /// <example><code>token.WithWorkloadIdentity().WithScopes(scope);</code></example>
    public static AccessTokenBuilder WithWorkloadIdentity(this AccessTokenBuilder builder) =>
        Register(builder, new AzureCredentialOptions().WithWorkloadIdentity());

    /// <summary>Selects a host-supplied Azure credential.</summary>
    /// <example><code>token.WithAzureCredential(credential).WithScopes(scope);</code></example>
    public static AccessTokenBuilder WithAzureCredential(this AccessTokenBuilder builder, TokenCredential credential) =>
        Register(builder, new AzureCredentialOptions().WithAzureCredential(credential));

    /// <summary>Reads the Azure source and credential reference from the named token's configuration.</summary>
    /// <example><code>token.WithAzureCredential(configuration.GetSection("AccessTokens:shipping"));</code></example>
    public static AccessTokenBuilder WithAzureCredential(this AccessTokenBuilder builder, IConfiguration configuration) =>
        Register(builder, new AzureCredentialOptions(configuration));

    private static AccessTokenBuilder Register(AccessTokenBuilder builder, AzureCredentialOptions identity) =>
        builder.FromFactory(new AzureAccessTokenSource(identity).AcquireAsync, identity.GetKind());
}
