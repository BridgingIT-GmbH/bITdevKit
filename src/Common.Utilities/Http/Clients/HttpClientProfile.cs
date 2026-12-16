// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Holds the selected policy and shared attempt state for one factory name.</summary>
/// <example><code>var summary = status.GetStatus("shipping");</code></example>
public sealed class HttpClientProfile
{
    internal readonly string name;
    internal readonly TimeProvider time;
    internal readonly ILogger logger;
    internal readonly HttpAuthenticationOptions auth = new();
    internal readonly Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
    internal readonly string[] roots = [];
    internal readonly string[] origins = [];
    internal readonly bool requireAuthentication;
    internal readonly bool requireHttps;
    internal readonly bool bypass;
    internal readonly bool disabledBearer;
    internal readonly bool idempotency;
    internal readonly string keyHeader;
    internal readonly bool writeRetries;
    internal readonly bool? replay;
    internal readonly bool broadcast;
    internal readonly bool sharedSecret;
    internal readonly bool invalid;
    internal readonly bool healthInvalid;
    internal readonly HttpClientHealthOptions health = HttpClientHealthOptions.Default;
    internal readonly HttpResilienceBuilder resilience = new();
    internal readonly ChaosHandler chaos;
    internal readonly HttpClientStatusProvider.Recorder recorder;
    internal readonly TimeSpan window;
    internal readonly int historyLimit;
    internal readonly bool hasTimeout;
    internal readonly bool metrics;
    internal readonly Uri address;
    internal readonly TimeSpan timeout = TimeSpan.FromSeconds(100);
    internal bool hostResilience;
    private HttpResilience pipeline;

    internal HttpClientProfile(HttpClientRegistration registration, IServiceProvider services, TimeProvider time, ILogger logger)
    {
        this.name = registration.name;
        this.time = time;
        this.logger = logger;
        this.broadcast = this.name == DevKitHttpRequestExtensions.BroadcastClient;
        var section = registration.section;
        var code = registration.code;
        var chaosOptions = new HttpChaosBuilder();
        try
        {
            this.requireAuthentication = code.requireAuthentication ?? Read("RequireAuthentication", false);
            this.requireHttps = code.requireHttps ?? Read("RequireHttps", false);
            this.bypass = code.ignoreValidation ?? Read("IgnoreServerCertificateValidation", false);
            this.auth = HttpAuthenticationOptions.Resolve(section, code.auth);
            this.roots = registration.Roots();
            this.origins = (code.origins.Count > 0 ? code.origins : section?.GetSection("TrustedOrigins")
                .GetChildren().Select(x => x.Value) ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            this.sharedSecret = this.broadcast && code.sharedSecret;
            this.metrics = code.metrics ?? Read("Metrics:Enabled", Read("Metrics", false));
            this.historyLimit = code.historyLimit ?? Read("HistoryLimit", 50);
            this.window = code.window ?? Read("TrafficWindow", TimeSpan.FromMinutes(15));
            this.idempotency = code.idempotent ?? Read("Idempotency:Enabled", Read("Idempotency", false));
            this.keyHeader = code.keyHeader ?? section?["Idempotency:HeaderName"] ?? "Idempotency-Key";
            this.writeRetries = code.writeRetries ?? Read("WriteRetries", Read("Idempotency:WriteRetries", false));
            this.replay = code.replay ?? section?.GetValue<bool?>("AuthenticationReplay");
            this.resilience.Configure(section, code);
            this.timeout = code.timeout ?? Read("Timeout", this.resilience.enabled ? this.resilience.total : this.timeout);
            this.hasTimeout = code.timeout.HasValue || section?["Timeout"] != null || this.resilience.enabled;
            var baseAddress = code.address ?? section?["BaseAddress"];
            if (baseAddress != null)
            {
                this.invalid = !Uri.TryCreate(baseAddress, UriKind.Absolute, out this.address) || !OriginPolicy.IsValid(this.address);
            }

            section?.GetSection("Headers").Bind(this.headers);
            foreach (var header in code.headers)
            {
                this.headers[header.Key] = header.Value;
            }

            var healthBuilder = new HttpClientHealthBuilder(HttpClientHealthOptions.Default with { });
            section?.GetSection("HealthCheck").Bind(healthBuilder.options);
            foreach (var configure in code.health)
            {
                configure(healthBuilder);
            }

            this.health = healthBuilder.options;
            this.healthInvalid = (this.requireAuthentication && this.health.AllowAnonymous) || !ValidTimeout(this.health.Timeout) ||
                string.IsNullOrWhiteSpace(this.health.Method) || this.health.ExpectedStatusCodes.Any(c => c is < 100 or > 599);
            if (!this.broadcast)
            {
                chaosOptions.Configure(section?.GetSection("Chaos"), code.chaos);
            }

            this.invalid |= code.conflict || this.auth.conflict || (this.requireHttps && this.bypass) ||
                !ValidTimeout(this.timeout) || this.historyLimit is < 0 or > 10000 ||
                this.window <= TimeSpan.Zero || this.window > TimeSpan.FromDays(365) ||
                this.origins.Any(origin => !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                    !OriginPolicy.Approve(uri, this.address, [origin], this.requireHttps) || uri.PathAndQuery != "/" || uri.Fragment.Length != 0) ||
                (this.address?.Scheme == "http" && (this.requireHttps || this.auth.certificate != null)) ||
                !this.ValidateHeaders() || !this.ValidateReferences(services, out this.disabledBearer);
        }
        catch (Exception)
        {
            this.invalid = true;
        }

        if (this.invalid)
        {
            logger.LogError("[HttpClients] Configuration error for {ClientName} (token={AccessTokenName})", this.name, this.auth.authorization?.Token);
        }
        else if (this.bypass)
        {
            logger.LogWarning("[HttpClients] Server certificate validation disabled for {ClientName}", this.name);
        }

        this.chaos = new ChaosHandler(chaosOptions);
        this.recorder = new HttpClientStatusProvider.Recorder(this, this.metrics ? services.GetService<IMetricsService>() : null);

        T Read<T>(string key, T fallback) => section == null ? fallback : section.GetValue(key, fallback);
    }

    internal HttpResilience GetPipeline() => LazyInitializer.EnsureInitialized(ref this.pipeline, () => new HttpResilience(this));

    internal void Configure(HttpClient client)
    {
        if (this.invalid)
        {
            // Keep relative requests inside the handler so a bad registration fails locally.
            client.BaseAddress ??= new Uri("https://invalid.invalid/");
            return;
        }

        if (this.address != null)
        {
            client.BaseAddress = this.address;
        }

        if (this.hasTimeout)
        {
            client.Timeout = this.timeout;
        }

        foreach (var header in this.headers)
        {
            client.DefaultRequestHeaders.Remove(header.Key);
            client.DefaultRequestHeaders.Add(header.Key, header.Value);
        }
    }

    internal bool Approve(HttpRequestMessage request, Uri clientAddress = null)
    {
        var origin = this.address ?? clientAddress;
        var target = request.RequestUri;
        if (!OriginPolicy.IsValid(target) || request.Headers.Host != null ||
            (target.Scheme != "https" && (this.requireHttps || this.auth.certificate != null || origin?.Scheme == "https")))
        {
            return false;
        }

        // An explicit origin list also constrains shared-secret and anonymous peers.
        if (this.broadcast && this.origins.Length == 0)
        {
            if (request.Options.TryGetValue(DevKitHttpRequestExtensions.Peer, out var peer) && peer == target)
            {
                return true;
            }

            if (origin == null)
            {
                return !this.requireAuthentication && this.auth.key == null && this.auth.certificate == null && this.auth.authorization == null;
            }
        }

        return OriginPolicy.Approve(target, origin, this.origins, this.requireHttps);
    }

    private bool ValidateReferences(IServiceProvider services, out bool disabled)
    {
        disabled = false;
        var available = services.GetRequiredService<IServiceProviderIsService>();
        var auth = this.auth;
        if (auth.authorization?.Token is { } name)
        {
            var result = services.GetService<IAccessTokenStatusProvider>()?.GetStatus(name);
            if (string.IsNullOrWhiteSpace(name) || result is not { IsSuccess: true })
            {
                return false;
            }

            var status = result.Value.Value;
            disabled = !status.Enabled;
            if ((this.requireAuthentication && disabled) ||
                (this.requireHttps && !disabled && (status.UsesHttp || status.IgnoreServerCertificateValidation)) ||
                status.State is "Configuration error" or "ConfigurationError" ||
                (!disabled && !available.IsService(typeof(IAccessTokenProvider))) ||
                (status.CertificateBound && !string.Equals(status.CertificateName, auth.certificate, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        foreach (var credential in new[] { auth.key?.Value, auth.authorization?.Password }.OfType<HttpAuthenticationOptions.Credential>())
        {
            if (credential.Secret != null ? string.IsNullOrWhiteSpace(credential.Secret) || !available.IsService(typeof(ISecretProvider))
                : credential.Source == null && (credential.Literal == null || (this.requireAuthentication && string.IsNullOrWhiteSpace(credential.Literal))))
            {
                return false;
            }
        }

        foreach (var certificateName in (this.bypass ? [] : this.roots).Concat(auth.certificate == null ? [] : [auth.certificate]))
        {
            if (string.IsNullOrWhiteSpace(certificateName) || !available.IsService(typeof(ICertificateProvider)))
            {
                return false;
            }

            var status = services.GetService<ICertificateStatusProvider>()?.GetStatus(certificateName);
            if (status is { IsFailure: true } || status?.Value.ErrorCode is "ConfigurationError" or "InvalidConfiguration")
            {
                return false;
            }
        }

        return !this.requireAuthentication || this.sharedSecret || auth.authorization != null || auth.key != null || auth.certificate != null;
    }

    private bool ValidateHeaders()
    {
        using var request = new HttpRequestMessage();
        foreach (var header in this.headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            request.Headers.Add(header.Key, header.Value);
        }

        if (this.auth.authorization is { Password: not null } basic &&
            (string.IsNullOrWhiteSpace(basic.User) || basic.User.Contains(':')))
        {
            return false;
        }

        var reserved = new HashSet<string>(this.headers.Keys, StringComparer.OrdinalIgnoreCase)
        {
            "Host", "Authorization", "Proxy-Authorization", "Cookie", "Content-Length", "Transfer-Encoding", CorrelationId.HeaderName
        };
        var validKey = this.auth.key switch
        {
            null => true,
            { Location: ApiKeyLocation.Header } key => Add(key.Name),
            { Location: ApiKeyLocation.Query } key => !string.IsNullOrEmpty(key.Name) &&
                key.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~'),
            _ => false
        };
        return validKey && (!this.idempotency || Add(this.keyHeader)) &&
            (!this.writeRetries || this.idempotency);

        bool Add(string header) => !string.IsNullOrWhiteSpace(header) && reserved.Add(header) &&
            request.Headers.TryAddWithoutValidation(header, "test");
    }

    private static bool ValidTimeout(TimeSpan timeout) => timeout > TimeSpan.Zero && timeout.TotalMilliseconds <= int.MaxValue;
}
