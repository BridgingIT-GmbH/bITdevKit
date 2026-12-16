// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web;

using System.Security.Cryptography.X509Certificates;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Configures the standard Broadcasting HTTP transport and receiver.</summary>
/// <example><code>services.AddBroadcasting().WithHttpTransport(o => o.SharedSecretFromConfiguration(configuration));</code></example>
public sealed class BroadcastingHttpOptions
{
    private Func<IServiceProvider, CancellationToken, ValueTask<string>> readSecret;
    private bool blankLiteral;
    private int invalidSecret;

    /// <summary>Gets or sets an optional process-specific base or receiver address.</summary>
    /// <example><code>var address = options.AdvertisedAddress;</code></example>
    public Uri AdvertisedAddress { get; set; }

    /// <summary>Gets or sets the internal receiver route.</summary>
    /// <example><code>var route = options.ReceiverRoute;</code></example>
    public string ReceiverRoute { get; set; } = "/_bdk/api/broadcasting";

    /// <summary>Gets or sets whether senders and receivers must authenticate.</summary>
    /// <example><code>var options = new BroadcastingHttpOptions { RequireAuthentication = true };</code></example>
    public bool RequireAuthentication { get; set; }

    /// <summary>Gets or sets whether both directions require HTTPS.</summary>
    /// <example><code>var options = new BroadcastingHttpOptions { RequireHttps = true };</code></example>
    public bool RequireHttps { get; set; }

    /// <summary>Gets the independently trusted peer origins.</summary>
    /// <example><code>options.TrustedOrigins.Add("https://orders.example");</code></example>
    public ICollection<string> TrustedOrigins { get; } = new List<string>();

    /// <summary>Gets whether both directions use the same shared secret source.</summary>
    /// <example><code>var usesSecret = options.SharedSecretEnabled;</code></example>
    public bool SharedSecretEnabled => this.readSecret != null;

    /// <summary>Gets the logical Secrets key used by both directions, if configured.</summary>
    /// <example><code>var key = options.SharedSecretKey;</code></example>
    public string SharedSecretKey { get; private set; }

    /// <summary>Gets the dedicated receiver policy, if explicitly selected.</summary>
    /// <example><code>var policyType = options.ReceiverPolicyType;</code></example>
    public Type ReceiverPolicyType { get; private set; }

    /// <summary>Gets whether incompatible receiver policies were selected for this transport.</summary>
    /// <example><code>var invalid = options.HasPolicyConflict;</code></example>
    public bool HasPolicyConflict { get; private set; }

    /// <summary>Gets or sets the required bearer audience.</summary>
    /// <example><code>options.Audience = "orders-broadcast";</code></example>
    public string Audience { get; set; }

    /// <summary>Gets or sets the only application authorized to publish with a bearer token.</summary>
    /// <example><code>options.ApplicationId = "orders-service";</code></example>
    public string ApplicationId { get; set; }

    /// <summary>Gets or sets the host's named bearer authentication scheme for this route.</summary>
    /// <example><code>options.BearerScheme = "PeerTokens";</code></example>
    public string BearerScheme { get; set; }

    /// <summary>Gets or sets the independent validator for a required TLS client certificate.</summary>
    /// <example><code>options.ClientCertificateValidator = IsTrustedPeer;</code></example>
    public Func<X509Certificate2, bool> ClientCertificateValidator { get; set; }

    /// <summary>Calculates the HTTP body limit required for a serialized envelope.</summary>
    /// <param name="maximumPayloadBytes">The maximum raw payload size in bytes.</param>
    /// <returns>The corresponding maximum request-body size in bytes.</returns>
    /// <example><code>var limit = options.GetRequestBodyLimit(65_536);</code></example>
    public long GetRequestBodyLimit(long maximumPayloadBytes) =>
        checked(16_384L + (4L * ((maximumPayloadBytes + 2L) / 3L)));

    internal void SelectReceiverPolicy(Type policy)
    {
        if (this.ReceiverPolicyType != null && this.ReceiverPolicyType != policy)
        {
            this.HasPolicyConflict = true;
            return;
        }

        this.ReceiverPolicyType = policy;
    }

    internal void SelectSharedSecret(
        Func<IServiceProvider, CancellationToken, ValueTask<string>> read,
        bool blankLiteral = false,
        string key = null)
    {
        this.SelectReceiverPolicy(typeof(SharedSecretBroadcastHttpReceiverPolicy));
        this.readSecret = read;
        this.blankLiteral = blankLiteral;
        this.SharedSecretKey = key;
    }

    internal async ValueTask<string> ReadSharedSecretAsync(IServiceProvider services, bool requireAuthentication, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = await this.readSecret(services, cancellationToken).ConfigureAwait(false);
        if (requireAuthentication && string.IsNullOrWhiteSpace(value))
        {
            if (!this.blankLiteral && Interlocked.Exchange(ref this.invalidSecret, 1) == 0)
            {
                services.GetService<ILogger<BroadcastingHttpOptions>>()?.LogError(
                    "[{LogKey}] {ClientName} requires a nonblank shared secret.",
                    "UTL", HttpBroadcastTransport.ClientName);
            }

            return null;
        }

        Interlocked.Exchange(ref this.invalidSecret, 0);
        return value;
    }

    internal bool HasInvalidReceiverSettings(IServiceProvider services)
    {
        if (this.HasPolicyConflict)
        {
            return true;
        }

        if (this.ReceiverPolicyType == typeof(BearerBroadcastHttpReceiverPolicy))
        {
            return string.IsNullOrWhiteSpace(this.Audience)
                || string.IsNullOrWhiteSpace(this.ApplicationId)
                || string.IsNullOrWhiteSpace(this.BearerScheme);
        }

        if (this.SharedSecretKey != null && (string.IsNullOrWhiteSpace(this.SharedSecretKey)
            || services.GetService<IServiceProviderIsService>()?.IsService(typeof(ISecretProvider)) != true))
        {
            return true;
        }

        return this.RequireAuthentication
            && (this.blankLiteral || (this.ClientCertificateValidator == null
                && services.GetService<IServiceProviderIsService>()?.IsService(typeof(IBroadcastHttpReceiverPolicy)) != true));
    }
}

/// <summary>Fluently configures one shared <see cref="BroadcastingHttpOptions"/> instance.</summary>
/// <example><code>var builder = new BroadcastingHttpOptionsBuilder(options).ReceiverRoute("/_bdk/api/broadcasting");</code></example>
public sealed class BroadcastingHttpOptionsBuilder
{
    /// <summary>Creates a builder that updates the supplied HTTP options instance.</summary>
    /// <param name="target">The HTTP options instance to update.</param>
    /// <example><code>var builder = new BroadcastingHttpOptionsBuilder(options);</code></example>
    public BroadcastingHttpOptionsBuilder(BroadcastingHttpOptions target)
    {
        this.Target = target ?? throw new ArgumentNullException(nameof(target));
    }

    private BroadcastingHttpOptions Target { get; }

    /// <summary>Sets the process-specific advertised base or receiver address.</summary>
    /// <example><code>options.AdvertisedAddress("https://orders.example");</code></example>
    public BroadcastingHttpOptionsBuilder AdvertisedAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            this.Target.AdvertisedAddress = null;
            return this;
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || !ConfiguredBroadcastNodeAddressResolver.IsValidAddress(uri))
        {
            throw new ArgumentException(
                "The advertised address must identify one concrete HTTP or HTTPS process.",
                nameof(address)
            );
        }

        this.Target.AdvertisedAddress = uri;
        return this;
    }

    /// <summary>Sets the receiver route below the host address.</summary>
    /// <example><code>options.ReceiverRoute("/internal/notify");</code></example>
    public BroadcastingHttpOptionsBuilder ReceiverRoute(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            throw new ArgumentException("The receiver route is required.", nameof(route));
        }

        this.Target.ReceiverRoute = $"/{route.Trim().Trim('/')}";
        return this;
    }

    /// <summary>Rejects anonymous peers and blank shared secrets. Requires independently approved destinations.</summary>
    /// <example><code>options.SharedSecretFromSecret("peer-key").RequireAuthentication();</code></example>
    public BroadcastingHttpOptionsBuilder RequireAuthentication(bool required = true)
    {
        this.Target.RequireAuthentication |= required;
        return this;
    }

    /// <summary>Requires HTTPS for inbound requests and validated HTTPS for outbound requests.</summary>
    /// <example><code>options.RequireHttps().WithTrustedOrigin("https://orders.example");</code></example>
    public BroadcastingHttpOptionsBuilder RequireHttps(bool required = true)
    {
        this.Target.RequireHttps |= required;
        return this;
    }

    /// <summary>Approves an exact scheme, host and effective port independently of discovery.</summary>
    /// <example><code>options.WithTrustedOrigin("https://orders.example");</code></example>
    public BroadcastingHttpOptionsBuilder WithTrustedOrigin(string origin)
    {
        this.Target.TrustedOrigins.Add(origin);
        return this;
    }

    /// <summary>Selects a fixed shared secret. A missing value defaults to empty. Whitespace is preserved.</summary>
    /// <example><code>options.SharedSecret(developmentKey);</code></example>
    public BroadcastingHttpOptionsBuilder SharedSecret(string secret = null)
    {
        this.Target.SelectSharedSecret((_, _) => ValueTask.FromResult(secret ?? string.Empty), string.IsNullOrWhiteSpace(secret));
        return this;
    }

    /// <summary>Reads the current setting once per send or receipt. A missing development setting means empty.</summary>
    /// <example><code>options.SharedSecretFromConfiguration(configuration);</code></example>
    public BroadcastingHttpOptionsBuilder SharedSecretFromConfiguration(
        IConfiguration configuration,
        string key = "Broadcasting:SharedSecret")
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        this.Target.SelectSharedSecret((_, _) => ValueTask.FromResult(configuration[key] ?? string.Empty));
        return this;
    }

    /// <summary>Reads a named text secret on each send or receipt. An unavailable secret always blocks the operation.</summary>
    /// <example><code>options.SharedSecretFromSecret("orders-broadcast");</code></example>
    public BroadcastingHttpOptionsBuilder SharedSecretFromSecret(string key)
    {
        this.Target.SelectSharedSecret(async (services, token) =>
        {
            var provider = services.GetService<ISecretProvider>();
            if (provider == null || string.IsNullOrWhiteSpace(key))
            {
                return null;
            }

            var result = await provider.GetAsync(key, token).ConfigureAwait(false);
            return result.IsSuccess ? result.Value?.Reveal() : null;
        }, key: key ?? string.Empty);
        return this;
    }

    /// <summary>Uses the named host scheme to authenticate a bearer token, then checks its audience and application identity.</summary>
    /// <example><code>options.RequireBearerToken("orders-broadcast", "orders-service", "PeerTokens");</code></example>
    public BroadcastingHttpOptionsBuilder RequireBearerToken(string audience, string applicationId, string scheme = "Bearer")
    {
        this.Target.SelectReceiverPolicy(typeof(BearerBroadcastHttpReceiverPolicy));
        this.Target.Audience = audience;
        this.Target.ApplicationId = applicationId;
        this.Target.BearerScheme = scheme;
        return this;
    }

    /// <summary>Requires HTTPS and a client certificate accepted by the supplied validator in addition to any receiver policy.</summary>
    /// <example><code>options.RequireClientCertificate(IsTrustedPeer);</code></example>
    public BroadcastingHttpOptionsBuilder RequireClientCertificate(Func<X509Certificate2, bool> validate)
    {
        this.Target.ClientCertificateValidator = validate ?? throw new ArgumentNullException(nameof(validate));
        return this;
    }
}
