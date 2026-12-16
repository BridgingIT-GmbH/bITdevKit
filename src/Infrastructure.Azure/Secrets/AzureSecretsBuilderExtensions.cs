// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.Azure;
using global::Azure.Core;
using global::Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Configuration;

/// <summary>Selects one Key Vault store with a five-minute default cache and the standard Secrets write switch.</summary>
/// <example><code>services.AddSecrets(s =&gt; s.WithAzureKeyVault(vaultUri, credential).AllowSecretOperations());</code></example>
public static class AzureSecretsBuilderExtensions
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Uses the chosen identity, defaulting to system-assigned managed identity.</summary>
    /// <example><code>secrets.WithAzureKeyVault(vaultUri, identity =&gt; identity.WithManagedIdentity(clientId));</code></example>
    public static SecretsBuilder WithAzureKeyVault(this SecretsBuilder builder, Uri vaultUri,
        Action<AzureCredentialOptions> configure = null, bool? trustClassificationTags = null) =>
        Register(builder, vaultUri, Settings(builder.Configuration), configure, trustClassificationTags);

    /// <summary>Uses one application-supplied credential for this vault.</summary>
    /// <example><code>secrets.WithAzureKeyVault(vaultUri, credential);</code></example>
    public static SecretsBuilder WithAzureKeyVault(this SecretsBuilder builder, Uri vaultUri,
        TokenCredential credential, bool? trustClassificationTags = null) =>
        builder.WithAzureKeyVault(vaultUri, identity => identity.WithAzureCredential(credential), trustClassificationTags);

    /// <summary>Uses a preconfigured SDK client. Trust classification tags only when tag writers may authorize disclosure.</summary>
    /// <example><code>secrets.WithAzureKeyVault(client, trustClassificationTags: true);</code></example>
    public static SecretsBuilder WithAzureKeyVault(this SecretsBuilder builder, SecretClient client, bool trustClassificationTags = false) =>
        builder.WithStore("AzureKeyVault", services => client == null ? null :
            new AzureKeyVaultSecretsProvider(client, trustClassificationTags, timeProvider: services.GetService<TimeProvider>()),
            CacheLifetime, $"Client/{AzureCredentialOptions.GetInstanceId(client)}/{trustClassificationTags}");

    /// <summary>Reads VaultUri, Identity, ClientId, CredentialName and TrustClassificationTags under Secrets:AzureKeyVault.</summary>
    /// <example><code>services.AddSecrets(configuration, s =&gt; s.WithAzureKeyVault());</code></example>
    public static SecretsBuilder WithAzureKeyVault(this SecretsBuilder builder, IConfiguration configuration = null,
        Action<AzureCredentialOptions> configure = null, bool? trustClassificationTags = null)
    {
        var settings = Settings(configuration ?? builder.Configuration);
        Uri.TryCreate(settings?["VaultUri"], UriKind.Absolute, out var uri);
        return Register(builder, uri, settings, configure, trustClassificationTags);
    }

    private static IConfiguration Settings(IConfiguration configuration)
    {
        var section = configuration?.GetSection("Secrets");
        var settings = section?.Exists() == true ? section : configuration;
        var vault = settings?.GetSection("AzureKeyVault");
        return vault?.Exists() == true ? vault : settings;
    }

    private static SecretsBuilder Register(SecretsBuilder builder, Uri uri, IConfiguration settings,
        Action<AzureCredentialOptions> configure, bool? trustClassificationTags)
    {
        var identity = new AzureCredentialOptions(settings);
        configure?.Invoke(identity);
        var trust = trustClassificationTags ?? (bool.TryParse(settings?["TrustClassificationTags"], out var enabled) && enabled);
        var vault = AzureCredentialOptions.IsValidVault(uri) ? uri : null;
        return builder.WithStore("AzureKeyVault", services =>
        {
            if (vault == null || identity.Resolve(services) is not { IsSuccess: true } choice)
            {
                return null;
            }

            return new AzureKeyVaultSecretsProvider(new SecretClient(vault, choice.Value), trust, timeProvider: services.GetService<TimeProvider>());
        }, CacheLifetime, $"{vault}/{identity.GetIdentity()}/{trust}");
    }
}
