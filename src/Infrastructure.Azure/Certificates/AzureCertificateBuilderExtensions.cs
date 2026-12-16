// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using System.Security.Cryptography.X509Certificates;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.Azure;
using global::Azure.Core;
using global::Azure.Security.KeyVault.Certificates;
using Microsoft.Extensions.Configuration;

/// <summary>Registers native Key Vault certificate sources without enabling Secrets or AccessTokens.</summary>
/// <example><code>services.AddCertificates(c =&gt; c.Add("client", b =&gt; b.FromAzureKeyVault(vault, "shipping")));</code></example>
public static class AzureCertificateBuilderExtensions
{
    /// <summary>Uses the chosen Azure identity, defaulting to system-assigned managed identity. Only unpinned versions poll.</summary>
    /// <example><code>builder.FromAzureKeyVault(vault, "shipping", identity =&gt; identity.WithWorkloadIdentity());</code></example>
    public static CertificateBuilder FromAzureKeyVault(this CertificateBuilder builder, Uri vaultUri, string certificateName,
        Action<AzureCredentialOptions> configure = null, string version = null, bool? requirePrivateKey = null)
    {
        var identity = new AzureCredentialOptions();
        configure?.Invoke(identity);
        return Register(builder, new KeyVaultCertificateSource(vaultUri, identity, version, requirePrivateKey), certificateName, version);
    }

    /// <summary>Uses the supplied credential for this certificate and its backing secret.</summary>
    /// <example><code>builder.FromAzureKeyVault(vault, "shipping", credential, version);</code></example>
    public static CertificateBuilder FromAzureKeyVault(this CertificateBuilder builder, Uri vaultUri, string certificateName,
        TokenCredential credential, string version = null, bool? requirePrivateKey = null) =>
        builder.FromAzureKeyVault(vaultUri, certificateName, identity => identity.WithAzureCredential(credential), version, requirePrivateKey);

    /// <summary>Uses a preconfigured certificate client for each load and reload.</summary>
    /// <example><code>builder.FromAzureKeyVault(client, "shipping", requirePrivateKey: true);</code></example>
    public static CertificateBuilder FromAzureKeyVault(this CertificateBuilder builder, CertificateClient client, string certificateName,
        string version = null, bool? requirePrivateKey = null) =>
        Register(builder, new KeyVaultCertificateSource(client, version, requirePrivateKey), certificateName, version);

    /// <summary>Captures vault addresses, names, versions and identities from the host's Certificates settings.</summary>
    /// <example><code>services.AddCertificates(configuration).WithAzureKeyVault(configuration);</code></example>
    public static CertificatesBuilder WithAzureKeyVault(this CertificatesBuilder builder, IConfiguration configuration)
    {
        var section = configuration is IConfigurationSection { Key: "Certificates" } settings ? settings : configuration.GetSection("Certificates");
        var registrations = section.GetSection("Registrations");
        var sources = new Dictionary<string, (KeyVaultCertificateSource Source, string Name)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in (registrations.Exists() ? registrations : section).GetChildren())
        {
            if (!string.Equals(item["Source"], "AzureKeyVault", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Uri.TryCreate(item["VaultUri"] ?? item["Vault"], UriKind.Absolute, out var uri);
            var source = new KeyVaultCertificateSource(uri, new AzureCredentialOptions(item), item["Version"],
                bool.TryParse(item["RequirePrivateKey"], out var required) ? required : null);
            sources[item.Key] = (source, item["CertificateName"] ?? item["Name"] ?? item.Key);
        }

        builder.Services.AddKeyedSingleton<ICertificateSource>("AzureKeyVault", (services, _) => new ConfiguredSource(services, sources));
        return builder;
    }

    private static CertificateBuilder Register(CertificateBuilder builder, KeyVaultCertificateSource source, string name, string version) =>
        builder.FromFactory((services, token) => source.LoadAsync(services, name, token), "AzureKeyVault", poll: version == null);

    private sealed class ConfiguredSource(IServiceProvider services, IReadOnlyDictionary<string, (KeyVaultCertificateSource Source, string Name)> sources)
        : ICertificateSource
    {
        /// <inheritdoc />
        /// <example><code>var result = await source.LoadAsync("client", cancellationToken);</code></example>
        public Task<Result<X509Certificate2>> LoadAsync(string name, CancellationToken cancellationToken = default) =>
            sources.TryGetValue(name, out var item)
                ? item.Source.LoadAsync(services, item.Name, cancellationToken)
                : Task.FromResult(Result<X509Certificate2>.Failure(new IntegrationError("ConfigurationError", "Vault source missing.", "Certificates", "Load")));
    }
}
