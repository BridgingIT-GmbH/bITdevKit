// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Frozen registration data. Runtime credentials are resolved only when acquiring a token.</summary>
/// <example><code>services.AddAccessTokens(tokens =&gt; tokens.Add("shipping", ConfigureShipping));</code></example>
public sealed class AccessTokenRegistration
{
    internal readonly string Name;
    internal readonly bool Enabled;
    internal readonly bool Required;
    internal readonly bool Background;
    internal readonly TimeSpan Timeout;
    internal readonly TimeSpan? Lifetime;
    internal readonly IReadOnlyList<string> Scopes;
    internal readonly IReadOnlyList<string> Roots = [];
    internal readonly IReadOnlyList<string> Origins = [];
    internal readonly string Source;
    internal readonly string Method;
    internal readonly string CertificateName;
    internal readonly string SecretName;
    internal readonly string ClientId;
    internal readonly string Issuer;
    internal readonly Uri Endpoint;
    internal readonly bool OAuthDiscovery;
    internal readonly bool CertificateBound;
    internal readonly bool Bypass;
    internal readonly bool IsOAuth;
    internal readonly string TokenType;
    internal readonly DateTimeOffset? FixedExpiry;
    internal readonly Func<IServiceProvider, string> Credential;
    internal readonly Type Provider;
    internal readonly Func<IServiceProvider, IReadOnlyList<string>, CancellationToken, Task<Result<AccessToken>>> Factory;
    internal readonly bool RequireHttps;
    internal readonly bool AllowEmptyClientSecret;
    internal string Invalid;

    internal AccessTokenRegistration(
        string name,
        Dictionary<string, object> values,
        IConfiguration configuration,
        HashSet<string> conflicts)
    {
        this.Name = name;
        string Read(string key) => values.GetValueOrDefault(key)?.ToString();
        bool Flag(string key, bool fallback = false)
        {
            if (!values.ContainsKey(key))
            {
                return fallback;
            }

            if (bool.TryParse(Read(key), out var value))
            {
                return value;
            }

            this.Invalid = "InvalidConfiguration";
            return fallback;
        }

        DateTimeOffset? Instant(string key)
        {
            if (!values.TryGetValue(key, out var value))
            {
                return null;
            }

            if (value is DateTimeOffset instant)
            {
                return instant;
            }

            if (DateTimeOffset.TryParse(value?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            {
                return date;
            }

            this.Invalid = "InvalidExpiry";
            return null;
        }

        IReadOnlyList<string> List(string key) =>
            Array.AsReadOnly(((values.GetValueOrDefault(key) as string[]) ?? []).Distinct(StringComparer.Ordinal).ToArray());

        Func<IServiceProvider, string> Resolve(string key)
        {
            var reference = Read(key + "Key");
            if (reference != null)
            {
                if (string.IsNullOrWhiteSpace(reference))
                {
                    this.Invalid = "InvalidConfiguration";
                    return null;
                }

                return services => (configuration ?? services.GetService<IConfiguration>())?[reference];
            }

            return values.GetValueOrDefault(key) switch
            {
                IConfigurationSection section => _ => section.Value,
                string literal => _ => literal,
                _ => null
            };
        }

        this.Enabled = Flag("Enabled", true) || conflicts.Any(c => c.EndsWith("Enabled", StringComparison.OrdinalIgnoreCase));
        this.Scopes = List("Scopes");
        this.Factory = values.GetValueOrDefault("Factory") as Func<IServiceProvider, IReadOnlyList<string>, CancellationToken, Task<Result<AccessToken>>>;
        this.Provider = values.GetValueOrDefault("Provider") as Type;
        var source = Read("Source") ?? (values.ContainsKey("Token") || values.ContainsKey("TokenKey") ? "Configuration" : "OAuth");
        this.Source = source.ToUpperInvariant() switch
        {
            "OAUTH" or "OAUTH2" or "CLIENTCREDENTIALS" => "OAuth",
            "CONFIGURATION" or "FIXED" => "Configuration",
            "MANAGEDIDENTITY" => "ManagedIdentity",
            "WORKLOADIDENTITY" => "WorkloadIdentity",
            "AZURECREDENTIAL" => "AzureCredential",
            "PROVIDER" => "Provider",
            _ => "Factory"
        };

        if (!this.Enabled)
        {
            this.Invalid = null;
            return;
        }

        // Project only serializable settings. Factories, references and credentials never enter a patch.
        using var section = new ConfigurationManager();
        var patch = new OptionsPatch();
        foreach (var key in new[] { nameof(Policy.Required), nameof(Policy.BackgroundRenewal), nameof(Policy.Timeout), nameof(Policy.Lifetime) })
        {
            if (values.TryGetValue(key, out var configured))
            {
                if (configured is string text) { section[key] = text; }
                else { patch.Set(key, configured); }
            }
        }

        var defaults = new Policy(!string.Equals(Read("FailurePolicy"), "Optional", StringComparison.OrdinalIgnoreCase), false, TimeSpan.FromSeconds(30), null);
        var settings = IntegrationSettings.Resolve(defaults, section, patch);
        var policy = settings.IsSuccess ? settings.Value : defaults;
        this.Timeout = policy.Timeout;
        this.Background = policy.BackgroundRenewal;
        this.Required = policy.Required;
        this.Lifetime = policy.Lifetime;
        if (settings.IsFailure || conflicts.Count != 0 || string.IsNullOrWhiteSpace(name) ||
            this.Timeout <= TimeSpan.Zero || this.Timeout.TotalMilliseconds > uint.MaxValue - 1 ||
            this.Lifetime <= TimeSpan.Zero || this.Scopes.Any(scope => string.IsNullOrWhiteSpace(scope) || scope.Any(char.IsWhiteSpace)))
        {
            this.Invalid = conflicts.Count == 0 ? "InvalidConfiguration" : "ConfigurationConflict";
        }

        if (this.Factory != null || this.Provider != null)
        {
            if (source == "Invalid" || (this.Source is "ManagedIdentity" or "WorkloadIdentity" or "AzureCredential" && this.Scopes.Count == 0))
            {
                this.Invalid = "InvalidConfiguration";
            }

            return;
        }

        if (this.Source == "Configuration")
        {
            this.Credential = Resolve("Token");
            this.TokenType = Read("TokenType") ?? "Bearer";
            this.FixedExpiry = Instant("ExpiresAt");
            if (!this.FixedExpiry.HasValue && Instant("IssuedAt") is { } issuedAt && this.Lifetime.HasValue)
            {
                try
                {
                    this.FixedExpiry = issuedAt + this.Lifetime;
                }
                catch (ArgumentOutOfRangeException)
                {
                    this.Invalid = "InvalidExpiry";
                }
            }

            if (this.Credential == null || !this.FixedExpiry.HasValue || (values.ContainsKey("Token") && values.ContainsKey("TokenKey")))
            {
                this.Invalid = "InvalidConfiguration";
            }

            return;
        }

        if (this.Source != "OAuth")
        {
            this.Invalid = "UnknownSource";
            return;
        }

        this.IsOAuth = true;
        this.ClientId = Read("ClientId");
        this.Credential = Resolve("ClientSecret");
        this.RequireHttps = Flag("RequireHttps");
        this.AllowEmptyClientSecret = Flag("AllowEmptyClientSecret", true);
        this.SecretName = Read("ClientSecretFromSecrets");
        this.CertificateName = Read("ClientCertificate") ?? Read("ClientAssertionCertificate");
        this.CertificateBound = Flag("CertificateBound");
        this.Bypass = Flag("IgnoreServerCertificateValidation");
        this.Roots = List("TrustedCertificateAuthorities");
        this.Origins = List("TrustedTokenOrigins");
        var protocol = Read("DiscoveryProtocol")?.ToUpperInvariant() ?? "OIDC";
        this.OAuthDiscovery = protocol == "OAUTH";
        var method = values.ContainsKey("ClientCertificate") ? "tls_client_auth" :
            values.ContainsKey("ClientAssertionCertificate") ? "private_key_jwt" : "client_secret_basic";
        this.Method = Read("AuthenticationMethod") ?? method;
        this.Issuer = Read("Authority");
        var address = this.Issuer ?? Read("TokenEndpoint");
        var credentials = new[] { "ClientSecret", "ClientSecretKey", "ClientSecretFromSecrets", "ClientCertificate", "ClientAssertionCertificate" };
        if (string.IsNullOrWhiteSpace(this.ClientId) ||
            (values.ContainsKey("Authority") == values.ContainsKey("TokenEndpoint")) ||
            !Uri.TryCreate(address, UriKind.Absolute, out this.Endpoint) ||
            !OriginPolicy.IsValid(this.Endpoint) || this.Endpoint.Fragment.Length > 0 ||
            (this.Issuer != null && this.Endpoint.Query.Length > 0) ||
            protocol is not ("OAUTH" or "OIDC" or "OPENIDCONNECT") ||
            this.Origins.Any(origin => !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || !OriginPolicy.IsValid(uri) || uri.PathAndQuery != "/" || uri.Fragment.Length != 0) ||
            this.Roots.Any(string.IsNullOrWhiteSpace) ||
            credentials.Count(values.ContainsKey) != 1 ||
            (this.Method != method && !(method == "client_secret_basic" && this.Method == "client_secret_post")) ||
            (this.CertificateBound && this.Method != "tls_client_auth") ||
            (this.Method == "tls_client_auth" && this.Endpoint.Scheme != "https") ||
            (this.SecretName == null && this.Credential == null && this.CertificateName == null) ||
            (this.CertificateName != null && string.IsNullOrWhiteSpace(this.CertificateName)) ||
            (this.SecretName != null && string.IsNullOrWhiteSpace(this.SecretName)))
        {
            this.Invalid = "InvalidConfiguration";
        }

        if (this.RequireHttps && (this.Bypass || this.Endpoint?.Scheme != Uri.UriSchemeHttps))
        {
            this.Invalid = "InsecureConfiguration";
        }

        if (!this.AllowEmptyClientSecret && values.GetValueOrDefault("ClientSecret") is string literal && string.IsNullOrWhiteSpace(literal))
        {
            this.Invalid = "InvalidConfiguration";
        }
    }

    internal void Validate(IServiceProvider services)
    {
        if (!this.Enabled || this.Invalid != null)
        {
            return;
        }

        var available = services.GetRequiredService<IServiceProviderIsService>();
        if ((this.Provider != null && !available.IsService(this.Provider)) ||
            (this.SecretName != null && !available.IsService(typeof(ISecretProvider))) ||
            ((this.CertificateName != null || this.Roots.Count > 0) && !available.IsService(typeof(ICertificateProvider))))
        {
            this.Invalid = "MissingCredentialProvider";
        }
    }

    private sealed record Policy(bool Required, bool BackgroundRenewal, TimeSpan Timeout, TimeSpan? Lifetime);
}
