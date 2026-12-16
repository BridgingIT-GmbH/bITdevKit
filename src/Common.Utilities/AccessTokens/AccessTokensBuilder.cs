// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Collects named credentials from host configuration and modules.</summary>
/// <example><code>services.AddAccessTokens(tokens =&gt; tokens.Add("shipping", t =&gt; t.Enabled(false)));</code></example>
public sealed class AccessTokensBuilder(IServiceCollection services)
{
    private readonly Dictionary<string, AccessTokenBuilder> registrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ServiceDescriptor> requirements = [];
    internal bool Metrics;
    internal bool HealthChecks;

    /// <summary>Gets the services being configured, for optional host integrations.</summary>
    /// <example><code>var services = tokens.Services;</code></example>
    public IServiceCollection Services { get; } = services;

    /// <summary>Configures a fixed purpose. Contributions of equal priority must agree.</summary>
    /// <example><code>tokens.Add("shipping", t =&gt; t.WithScopes("shipping.read"));</code></example>
    public AccessTokensBuilder Add(string name, Action<AccessTokenBuilder> configure)
    {
        var registration = this.Registration(name);
        try
        {
            configure?.Invoke(registration);
        }
        catch (Exception)
        {
            registration.MarkInvalid();
        }

        return this;
    }

    /// <summary>Enables DevKit counters and duration histograms when metrics are available.</summary>
    /// <example><code>tokens.WithMetrics();</code></example>
    public AccessTokensBuilder WithMetrics(bool enabled = true)
    {
        this.Metrics = enabled;
        return this;
    }

    /// <summary>Registers a local, aggregate readiness check.</summary>
    /// <example><code>tokens.WithHealthChecks();</code></example>
    public AccessTokensBuilder WithHealthChecks()
    {
        if (!this.HealthChecks)
        {
            this.Services.AddLogging().AddHealthChecks().AddCheck<AccessTokensHealthCheck>("AccessTokens", tags: ["ready", "access_tokens"]);
            this.HealthChecks = true;
        }

        return this;
    }

    internal void Bind(IConfiguration configuration)
    {
        var section = configuration is IConfigurationSection source && source.Key.Equals("AccessTokens", StringComparison.OrdinalIgnoreCase)
            ? configuration : configuration.GetSection("AccessTokens");
        foreach (var child in section.GetChildren())
        {
            this.Registration(child.Key).Bind(configuration, child);
        }
    }

    internal IEnumerable<AccessTokenRegistration> Resolve() =>
        this.registrations.Values.Select(builder => builder.Resolve());

    // Rebuild requirements when a later module overrides an earlier configuration source.
    internal void RegisterRequirements()
    {
        foreach (var requirement in this.requirements)
        {
            this.Services.Remove(requirement);
        }

        this.requirements.Clear();
        foreach (var registration in this.Resolve().Where(r => r.Enabled && r.IsOAuth && r.Invalid == null))
        {
            if (registration.SecretName != null)
            {
                var descriptor = ServiceDescriptor.Singleton(new SecretConsumer(registration.SecretName, "AccessTokens", registration.Name));
                this.Services.Add(descriptor);
                this.requirements.Add(descriptor);
            }

            foreach (var root in registration.Roots)
            {
                var descriptor = ServiceDescriptor.Singleton(new CertificateRequirement(root, "AccessTokens:" + registration.Name, CertificatePurpose.CertificateAuthority));
                this.Services.Add(descriptor);
                this.requirements.Add(descriptor);
            }

            if (registration.CertificateName != null)
            {
                var purpose = registration.Method == "private_key_jwt" ? CertificatePurpose.Signing : CertificatePurpose.ClientAuthentication;
                var descriptor = ServiceDescriptor.Singleton(new CertificateRequirement(registration.CertificateName, "AccessTokens:" + registration.Name, purpose));
                this.Services.Add(descriptor);
                this.requirements.Add(descriptor);
            }
        }
    }

    private AccessTokenBuilder Registration(string name)
    {
        name = name?.Trim() ?? "";
        if (!this.registrations.TryGetValue(name, out var registration))
        {
            this.registrations[name] = registration = new AccessTokenBuilder(name);
        }

        return registration;
    }
}

/// <summary>Configures a named application credential and its fixed scopes.</summary>
/// <example><code>tokens.Add("shipping", token =&gt; token.WithClientId("client").WithClientSecret(secret));</code></example>
public sealed class AccessTokenBuilder(string name)
{
    private readonly Dictionary<string, object> settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object> overrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> conflicts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> origins = new(StringComparer.OrdinalIgnoreCase);
    private IConfiguration configuration;

    /// <summary>Gets the registration name used for dependency lookups.</summary>
    /// <example><code>var purpose = token.Name;</code></example>
    public string Name { get; } = name;

    /// <summary>Disables validation, source creation, acquisition and readiness for this registration when false.</summary>
    /// <example><code>token.Enabled(environment.IsProduction());</code></example>
    public AccessTokenBuilder Enabled(bool enabled = true) => this.Set("Enabled", enabled);

    /// <summary>Requires a validated HTTPS connection to the issuer and any discovered token endpoint.</summary>
    /// <example><code>token.WithAuthority(issuer).RequireHttps();</code></example>
    public AccessTokenBuilder RequireHttps(bool required = true) => this.Set("RequireHttps", required);

    /// <summary>Sets the fixed scopes sent on every acquisition.</summary>
    /// <example><code>token.WithScopes("shipping.read", "shipping.write");</code></example>
    public AccessTokenBuilder WithScopes(params string[] scopes) => this.Set("Scopes", scopes?.ToArray());

    /// <summary>Enables proactive renewal after the first successful demand.</summary>
    /// <example><code>token.WithBackgroundRenewal();</code></example>
    public AccessTokenBuilder WithBackgroundRenewal(bool enabled = true) => this.Set("BackgroundRenewal", enabled);

    /// <summary>Marks an unusable token as degraded instead of unhealthy.</summary>
    /// <example><code>token.Optional();</code></example>
    public AccessTokenBuilder Optional() => this.Required(false);

    /// <summary>Controls the severity of failures when readiness is enabled.</summary>
    /// <example><code>token.Required();</code></example>
    public AccessTokenBuilder Required(bool required = true) => this.Set("Required", required);

    /// <summary>Sets the overall time limit for the shared acquisition.</summary>
    /// <example><code>token.WithTimeout(TimeSpan.FromSeconds(10));</code></example>
    public AccessTokenBuilder WithTimeout(TimeSpan timeout) => this.Set("Timeout", timeout);

    /// <summary>Supplies a fallback lifetime for a fresh credential, or a duration relative to a fixed issue date.</summary>
    /// <example><code>token.WithLifetime(TimeSpan.FromMinutes(10));</code></example>
    public AccessTokenBuilder WithLifetime(TimeSpan lifetime) => this.Set("Lifetime", lifetime);

    /// <summary>Specifies the original issue time of a configured credential.</summary>
    /// <example><code>token.WithIssuedAt(issuedAt);</code></example>
    public AccessTokenBuilder WithIssuedAt(DateTimeOffset issuedAt) => this.Set("IssuedAt", issuedAt);

    /// <summary>Specifies a fixed credential's absolute expiration.</summary>
    /// <example><code>token.WithExpiresAt(expiration);</code></example>
    public AccessTokenBuilder WithExpiresAt(DateTimeOffset expiresAt) => this.Set("ExpiresAt", expiresAt);

    /// <summary>Reads an existing credential from a configuration key on acquisition.</summary>
    /// <example><code>token.FromConfiguration("Partner:Token").WithExpiresAt(expiration);</code></example>
    public AccessTokenBuilder FromConfiguration(string key) => this.Set("Source", "Configuration").Set("TokenKey", key);

    /// <summary>Uses the supplied credential until its fixed expiration.</summary>
    /// <example><code>token.FromToken(value, expiration);</code></example>
    public AccessTokenBuilder FromToken(string value, DateTimeOffset expiresAt, string type = "Bearer") =>
        this.Set("Source", "Configuration").Set("Token", value).Set("TokenType", type).WithExpiresAt(expiresAt);

    /// <summary>Resolves an application source in a fresh scope per attempt.</summary>
    /// <example><code>token.FromProvider&lt;ShippingTokenSource&gt;();</code></example>
    public AccessTokenBuilder FromProvider<TProvider>()
        where TProvider : class, IAccessTokenSource => this.Set("Source", "Provider").Set("Provider", typeof(TProvider));

    /// <summary>Invokes a scoped asynchronous factory once for each shared attempt.</summary>
    /// <example><code>token.FromFactory((services, ct) =&gt; issuer.GetAsync(ct));</code></example>
    public AccessTokenBuilder FromFactory(Func<IServiceProvider, CancellationToken, Task<Result<AccessToken>>> factory) =>
        this.FromFactory((services, _, ct) => factory(services, ct));

    /// <summary>Invokes a factory that consumes the registration's scopes. Adapters may supply a source kind.</summary>
    /// <example><code>token.FromFactory((services, scopes, ct) =&gt; issuer.GetAsync(scopes, ct));</code></example>
    public AccessTokenBuilder FromFactory(Func<IServiceProvider, IReadOnlyList<string>, CancellationToken, Task<Result<AccessToken>>> factory, string source = "Factory") =>
        this.Set("Source", source).Set("Factory", factory);

    /// <summary>Discovers a token endpoint for an exact issuer using OIDC by default.</summary>
    /// <example><code>token.WithAuthority("https://id.example.com/tenant");</code></example>
    public AccessTokenBuilder WithAuthority(string issuer) => this.Set("Source", "OAuth").Set("Authority", issuer);

    /// <summary>Skips discovery and uses an explicitly approved token endpoint.</summary>
    /// <example><code>token.WithTokenEndpoint("https://id.example.com/token");</code></example>
    public AccessTokenBuilder WithTokenEndpoint(string endpoint) => this.Set("Source", "OAuth").Set("TokenEndpoint", endpoint);

    /// <summary>Selects OAuth authorization server metadata in place of OpenID Connect discovery.</summary>
    /// <example><code>token.WithOAuthDiscovery();</code></example>
    public AccessTokenBuilder WithOAuthDiscovery() => this.Set("DiscoveryProtocol", "OAuth");

    /// <summary>Approves one additional origin for discovered token endpoints.</summary>
    /// <example><code>token.WithTrustedTokenOrigin("https://login.example.com");</code></example>
    public AccessTokenBuilder WithTrustedTokenOrigin(string origin)
    {
        this.origins.Add(origin);
        return this;
    }

    /// <summary>Supplies the application client identifier.</summary>
    /// <example><code>token.WithClientId("shipping-service");</code></example>
    public AccessTokenBuilder WithClientId(string clientId) => this.Set("ClientId", clientId);

    /// <summary>Uses a literal secret, including an explicit empty development secret.</summary>
    /// <example><code>token.WithClientSecret(secret);</code></example>
    public AccessTokenBuilder WithClientSecret(string value, bool? allowEmpty = null) =>
        this.SetSecret("ClientSecret", value, allowEmpty);

    /// <summary>Rereads a configured secret during acquisition and renewal.</summary>
    /// <example><code>token.WithClientSecretFromConfiguration("Partner:Secret");</code></example>
    public AccessTokenBuilder WithClientSecretFromConfiguration(string key, bool? allowEmpty = null) =>
        this.SetSecret("ClientSecretKey", key, allowEmpty);

    /// <summary>Resolves a text credential through the single Secrets provider.</summary>
    /// <example><code>token.WithClientSecretFromSecrets("shipping-secret", allowEmpty: false);</code></example>
    public AccessTokenBuilder WithClientSecretFromSecrets(string key, bool? allowEmpty = null) =>
        this.SetSecret("ClientSecretFromSecrets", key, allowEmpty);

    /// <summary>Uses form-based client secret authentication with issuers that require it.</summary>
    /// <example><code>token.WithClientSecretPost();</code></example>
    public AccessTokenBuilder WithClientSecretPost(bool enabled = true) => this.Set("AuthenticationMethod", enabled ? "client_secret_post" : "client_secret_basic");

    /// <summary>Signs a private key assertion with a named certificate.</summary>
    /// <example><code>token.WithClientAssertionCertificate("shipping-signer");</code></example>
    public AccessTokenBuilder WithClientAssertionCertificate(string certificateName) => this.Set("ClientAssertionCertificate", certificateName);

    /// <summary>Presents a named client identity on the token request only.</summary>
    /// <example><code>token.WithClientCertificate("shipping-client");</code></example>
    public AccessTokenBuilder WithClientCertificate(string certificateName) => this.Set("ClientCertificate", certificateName);

    /// <summary>Requires the same mTLS certificate generation for token acquisition and API dispatch.</summary>
    /// <example><code>token.WithClientCertificate("shipping-client").WithCertificateBinding();</code></example>
    public AccessTokenBuilder WithCertificateBinding(bool enabled = true) => this.Set("CertificateBound", enabled);

    /// <summary>Trusts a named private root for OAuth discovery and acquisition.</summary>
    /// <example><code>token.WithTrustedCertificateAuthority("identity-root");</code></example>
    public AccessTokenBuilder WithTrustedCertificateAuthority(string certificateName)
    {
        this.roots.Add(certificateName);
        return this;
    }

    /// <summary>Explicitly bypasses server validation for development issuers.</summary>
    /// <example><code>token.IgnoreServerCertificateValidation(environment.IsDevelopment());</code></example>
    public AccessTokenBuilder IgnoreServerCertificateValidation(bool enabled = true) => this.Set("IgnoreServerCertificateValidation", enabled);

    internal void Bind(IConfiguration root, IConfigurationSection section)
    {
        this.configuration = root;
        foreach (var field in section.GetChildren())
        {
            object value = field.Key.ToUpperInvariant() switch
            {
                "SCOPES" or "TRUSTEDCERTIFICATEAUTHORITIES" or "TRUSTEDTOKENORIGINS" =>
                    field.Value?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? field.GetChildren().Select(c => c.Value).ToArray(),
                "TOKEN" or "CLIENTSECRET" => field,
                _ => field.Value
            };
            this.Assign(this.settings, field.Key, value);
        }
    }

    internal void MarkInvalid() => this.conflicts.Add("Configuration");

    internal AccessTokenRegistration Resolve()
    {
        var selected = new Dictionary<string, object>(this.settings, StringComparer.OrdinalIgnoreCase);
        var conflicts = this.conflicts.Where(k => !this.overrides.ContainsKey(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        void Replace(params string[] keys)
        {
            if (!keys.Any(this.overrides.ContainsKey))
            {
                return;
            }

            foreach (var key in keys)
            {
                selected.Remove(key);
                conflicts.Remove(key);
            }
        }

        Replace("Token", "TokenKey");
        Replace("Authority", "TokenEndpoint");
        Replace("ClientSecret", "ClientSecretKey", "ClientSecretFromSecrets", "ClientCertificate", "ClientAssertionCertificate");
        var selectsCertificate = this.overrides.ContainsKey("ClientCertificate") || this.overrides.ContainsKey("ClientAssertionCertificate");
        var selectsSecret = this.overrides.ContainsKey("ClientSecret") || this.overrides.ContainsKey("ClientSecretKey") ||
            this.overrides.ContainsKey("ClientSecretFromSecrets");
        if (selectsCertificate || (selectsSecret && selected.GetValueOrDefault("AuthenticationMethod") is "private_key_jwt" or "tls_client_auth"))
        {
            selected.Remove("AuthenticationMethod");
        }

        if (selectsSecret || this.overrides.ContainsKey("ClientAssertionCertificate"))
        {
            selected.Remove("CertificateBound");
        }

        foreach (var (key, value) in this.overrides)
        {
            selected[key] = value;
        }

        if (this.roots.Count > 0)
        {
            selected["TrustedCertificateAuthorities"] = this.roots.ToArray();
        }

        if (this.origins.Count > 0)
        {
            selected["TrustedTokenOrigins"] = this.origins.ToArray();
        }

        return new AccessTokenRegistration(this.Name, selected, this.configuration, conflicts);
    }

    private AccessTokenBuilder SetSecret(string key, string value, bool? allowEmpty)
    {
        if (allowEmpty.HasValue)
        {
            this.Set("AllowEmptyClientSecret", allowEmpty.Value);
        }

        return this.Set(key, value);
    }

    private AccessTokenBuilder Set(string key, object value)
    {
        this.Assign(this.overrides, key, value);
        return this;
    }

    private void Assign(Dictionary<string, object> layer, string key, object value)
    {
        if (key is "Required" or "RequireHttps" && layer.GetValueOrDefault(key) is bool earlier && value is bool current)
        {
            layer[key] = earlier || current;
            return;
        }

        if (layer.TryGetValue(key, out var previous) && !Equals(previous, value) &&
            !(previous is string[] left && value is string[] right && left.SequenceEqual(right)) &&
            !(previous is IConfigurationSection a && value is IConfigurationSection b && a.Path == b.Path && a.Value == b.Value))
        {
            this.conflicts.Add(layer == this.overrides ? "Fluent:" + key : key);
        }

        layer[key] = value;
    }
}
