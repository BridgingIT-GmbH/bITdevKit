// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;

/// <summary>Overrides configuration for a single named or typed HTTP client.</summary>
/// <example><code>services.AddHttpClient("shipping").Configure(c =&gt; c.WithAccessToken("shipping-token"));</code></example>
public sealed class HttpClientConfigurationBuilder
{
    internal readonly HttpAuthenticationOptions auth = new();
    internal readonly List<string> roots = [];
    internal readonly List<string> origins = [];
    internal readonly Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<Action<HttpClientHealthBuilder>> health = [];
    internal readonly List<Action<HttpChaosBuilder>> chaos = [];
    internal readonly List<Action<HttpResilienceBuilder>> resilience = [];
    internal string address;
    internal TimeSpan? timeout;
    internal bool? ignoreValidation;
    internal bool? metrics;
    internal bool? requireAuthentication;
    internal bool? requireHttps;
    internal bool? resilient;
    internal bool? idempotent;
    internal string keyHeader;
    internal bool? writeRetries;
    internal bool? replay;
    internal bool sharedSecret;
    internal int? historyLimit;
    internal TimeSpan? window;
    internal bool conflict;

    internal HttpClientConfigurationBuilder() { }

    /// <summary>Sets the base URL and its approved origin.</summary>
    /// <example><code>client.WithBaseAddress("https://shipping.example/");</code></example>
    public HttpClientConfigurationBuilder WithBaseAddress(string address)
    {
        this.Assign(ref this.address, address ?? "");
        return this;
    }

    /// <summary>Sets the operation timeout across credentials and attempts.</summary>
    /// <example><code>client.WithTimeout(TimeSpan.FromSeconds(15));</code></example>
    public HttpClientConfigurationBuilder WithTimeout(TimeSpan timeout)
    {
        this.Assign(ref this.timeout, timeout);
        return this;
    }

    /// <summary>Sets a constant, noncredential request header.</summary>
    /// <example><code>client.WithHeader("Accept", "application/json");</code></example>
    public HttpClientConfigurationBuilder WithHeader(string name, string value)
    {
        this.conflict |= this.headers.TryGetValue(name, out var previous) && previous != value;
        this.headers[name] = value;
        return this;
    }

    /// <summary>Approves an additional origin without relaxing the TLS requirement.</summary>
    /// <example><code>client.WithTrustedOrigin("https://partner.example");</code></example>
    public HttpClientConfigurationBuilder WithTrustedOrigin(string origin)
    {
        this.origins.Add(origin);
        return this;
    }

    /// <summary>Requires a configured authentication method, nonblank credentials and enabled token references.</summary>
    /// <example><code>client.WithAccessToken("shipping").RequireAuthentication();</code></example>
    public HttpClientConfigurationBuilder RequireAuthentication(bool required = true)
    {
        this.requireAuthentication = this.requireAuthentication == true || required;
        return this;
    }

    /// <summary>Requires HTTPS with server validation for the API and any associated OAuth issuer.</summary>
    /// <example><code>client.WithBaseAddress(url).RequireHttps();</code></example>
    public HttpClientConfigurationBuilder RequireHttps(bool required = true)
    {
        this.requireHttps = this.requireHttps == true || required;
        return this;
    }

    /// <summary>Supplies a fixed API key.</summary>
    /// <example><code>client.WithApiKey(key);</code></example>
    public HttpClientConfigurationBuilder WithApiKey(string value, string headerName = "X-Api-Key") =>
        this.WithApiKey(value, ApiKeyLocation.Header, headerName);

    /// <summary>Supplies a fixed API key in a header or query parameter with an optional custom name.</summary>
    /// <example><code>client.WithApiKey(key, ApiKeyLocation.Query, "access_key");</code></example>
    public HttpClientConfigurationBuilder WithApiKey(string value, ApiKeyLocation location, string name = null)
    {
        this.auth.SetKey(location, name, new(Literal: value));
        return this;
    }

    /// <summary>Reads a Secrets key once for each operation.</summary>
    /// <example><code>client.WithApiKeyFromSecret("shipping-key");</code></example>
    public HttpClientConfigurationBuilder WithApiKeyFromSecret(string key, string headerName = "X-Api-Key") =>
        this.WithApiKeyFromSecret(key, ApiKeyLocation.Header, headerName);

    /// <summary>Resolves one named secret per operation and sends it in a header or query parameter.</summary>
    /// <example><code>client.WithApiKeyFromSecret("weather-key", ApiKeyLocation.Query);</code></example>
    public HttpClientConfigurationBuilder WithApiKeyFromSecret(string key, ApiKeyLocation location, string name = null)
    {
        this.auth.SetKey(location, name, new(Secret: key ?? ""));
        return this;
    }

    /// <summary>Reads the referenced configuration value for each operation.</summary>
    /// <example><code>client.WithApiKeyFromConfiguration(configuration, "Shipping:ApiKey");</code></example>
    public HttpClientConfigurationBuilder WithApiKeyFromConfiguration(IConfiguration configuration, string path, string headerName = "X-Api-Key") =>
        this.WithApiKeyFromConfiguration(configuration, path, ApiKeyLocation.Header, headerName);

    /// <summary>Reads the configured key per operation and sends it in a header or query parameter.</summary>
    /// <example><code>client.WithApiKeyFromConfiguration(configuration, "Weather:Key", ApiKeyLocation.Query, "key");</code></example>
    public HttpClientConfigurationBuilder WithApiKeyFromConfiguration(IConfiguration configuration, string path, ApiKeyLocation location, string name = null)
    {
        this.auth.SetKey(location, name, new(Source: configuration, Path: path));
        return this;
    }

    /// <summary>Selects HTTP Basic authentication with a fixed password.</summary>
    /// <example><code>client.WithBasicAuthentication(user, password);</code></example>
    public HttpClientConfigurationBuilder WithBasicAuthentication(string userName, string password)
    {
        this.auth.SetAuthorization(new(User: userName, Password: new(Literal: password)));
        return this;
    }

    /// <summary>Selects Basic authentication with a Secrets password.</summary>
    /// <example><code>client.WithBasicAuthenticationFromSecret(user, "shipping-password");</code></example>
    public HttpClientConfigurationBuilder WithBasicAuthenticationFromSecret(string userName, string key)
    {
        this.auth.SetAuthorization(new(User: userName, Password: new(Secret: key ?? "")));
        return this;
    }

    /// <summary>Reads the referenced Basic password for each operation.</summary>
    /// <example><code>client.WithBasicAuthenticationFromConfiguration(user, configuration, "Shipping:Password");</code></example>
    public HttpClientConfigurationBuilder WithBasicAuthenticationFromConfiguration(string userName, IConfiguration configuration, string path)
    {
        this.auth.SetAuthorization(new(User: userName, Password: new(Source: configuration, Path: path)));
        return this;
    }

    /// <summary>Uses the named bearer token and its renewal policy.</summary>
    /// <example><code>client.WithAccessToken("shipping-token");</code></example>
    public HttpClientConfigurationBuilder WithAccessToken(string name)
    {
        this.auth.SetAuthorization(new(Token: name ?? ""));
        return this;
    }

    /// <summary>Presents the current generation of a named certificate for mutual TLS.</summary>
    /// <example><code>client.WithClientCertificate("shipping-client");</code></example>
    public HttpClientConfigurationBuilder WithClientCertificate(string name)
    {
        this.auth.SetCertificate(name);
        return this;
    }

    /// <summary>Selects a named private root for this client.</summary>
    /// <example><code>client.WithTrustedCertificateAuthority("shipping-ca");</code></example>
    public HttpClientConfigurationBuilder WithTrustedCertificateAuthority(string name)
    {
        this.roots.Add(name);
        return this;
    }

    /// <summary>Explicitly bypasses server authentication for this development client.</summary>
    /// <example><code>client.IgnoreServerCertificateValidation(false);</code></example>
    public HttpClientConfigurationBuilder IgnoreServerCertificateValidation(bool enabled = true)
    {
        this.Assign(ref this.ignoreValidation, enabled);
        return this;
    }

    /// <summary>Records bounded measurements on the DevKit meter.</summary>
    /// <example><code>client.WithMetrics();</code></example>
    public HttpClientConfigurationBuilder WithMetrics(bool enabled = true)
    {
        this.Assign(ref this.metrics, enabled);
        return this;
    }

    /// <summary>Selects the transient retry and circuit breaker policies.</summary>
    /// <example><code>client.WithResilience();</code></example>
    public HttpClientConfigurationBuilder WithResilience(bool enabled = true)
    {
        this.Assign(ref this.resilient, enabled);
        return this;
    }

    /// <summary>Customizes transient failure handling and time budgets.</summary>
    /// <example><code>client.WithResilience(r =&gt; r.WithRetries(1));</code></example>
    public HttpClientConfigurationBuilder WithResilience(Action<HttpResilienceBuilder> configure)
    {
        this.WithResilience();
        this.resilience.Add(configure);
        return this;
    }

    /// <summary>Propagates a stable write key without automatically enabling retries.</summary>
    /// <example><code>client.WithIdempotency();</code></example>
    public HttpClientConfigurationBuilder WithIdempotency(string headerName = "Idempotency-Key")
    {
        this.Assign(ref this.idempotent, true);
        this.Assign(ref this.keyHeader, headerName);
        return this;
    }

    /// <summary>Enables or disables propagation of write keys.</summary>
    /// <example><code>client.WithIdempotency(false);</code></example>
    public HttpClientConfigurationBuilder WithIdempotency(bool enabled)
    {
        this.Assign(ref this.idempotent, enabled);
        return this;
    }

    /// <summary>Opts into replay for writes protected by partner deduplication.</summary>
    /// <example><code>client.WithWriteRetries();</code></example>
    public HttpClientConfigurationBuilder WithWriteRetries(bool enabled = true)
    {
        this.Assign(ref this.writeRetries, enabled);
        return this;
    }

    /// <summary>Allows an additional authentication attempt for replayable requests.</summary>
    /// <example><code>client.WithAuthenticationReplay();</code></example>
    public HttpClientConfigurationBuilder WithAuthenticationReplay(bool enabled = true)
    {
        this.Assign(ref this.replay, enabled);
        return this;
    }

    /// <summary>Declares a separately validated Broadcasting credential.</summary>
    /// <example><code>client.WithBroadcastSharedSecret();</code></example>
    public HttpClientConfigurationBuilder WithBroadcastSharedSecret()
    {
        this.sharedSecret = true;
        return this;
    }

    /// <summary>Customizes server-side diagnostic checks.</summary>
    /// <example><code>client.WithHealthCheck(h =&gt; h.Enabled(false));</code></example>
    public HttpClientConfigurationBuilder WithHealthCheck(Action<HttpClientHealthBuilder> configure)
    {
        this.health.Add(configure);
        return this;
    }

    /// <summary>Selects the diagnostic endpoint and optional overrides.</summary>
    /// <example><code>client.WithHealthCheck("/health");</code></example>
    public HttpClientConfigurationBuilder WithHealthCheck(string endpoint, Action<HttpClientHealthBuilder> configure = null)
    {
        this.health.Add(h => h.WithEndpoint(endpoint));
        if (configure != null) { this.health.Add(configure); }

        return this;
    }

    /// <summary>Configures ordered fault simulations.</summary>
    /// <example><code>client.WithChaos(chaos =&gt; chaos.Enabled(false));</code></example>
    public HttpClientConfigurationBuilder WithChaos(Action<HttpChaosBuilder> configure)
    {
        this.chaos.Add(configure);
        return this;
    }

    /// <summary>Limits retained logical outcomes separately from the traffic sample.</summary>
    /// <example><code>client.WithHistoryLimit(100);</code></example>
    public HttpClientConfigurationBuilder WithHistoryLimit(int limit)
    {
        this.Assign(ref this.historyLimit, limit);
        return this;
    }

    /// <summary>Sets the rolling period used for traffic statistics.</summary>
    /// <example><code>client.WithTrafficWindow(TimeSpan.FromMinutes(5));</code></example>
    public HttpClientConfigurationBuilder WithTrafficWindow(TimeSpan window)
    {
        this.Assign(ref this.window, window);
        return this;
    }

    private void Assign<T>(ref T field, T value)
    {
        this.conflict |= field != null && !Equals(field, value);
        field = value;
    }
}
