// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Holds an application credential. Use only its type and value to authenticate the selected request.</summary>
/// <example><code>var token = new AccessToken(value, clock.GetUtcNow().AddHours(1));</code></example>
[DebuggerDisplay("{Type} [REDACTED]")]
public sealed class AccessToken
{
    /// <summary>Creates a credential. Omit expiration only for a source with an explicit lifetime policy.</summary>
    /// <example><code>var token = new AccessToken(value, expiresAt);</code></example>
    public AccessToken(string value, DateTimeOffset expiresAt = default, string type = "Bearer")
    {
        this.Value = value;
        this.ExpiresAt = expiresAt.ToUniversalTime();
        this.Type = type;
    }

    /// <summary>Creates a credential from an issuer response.</summary>
    /// <example><code>var token = new AccessToken(value, "Bearer", expiration);</code></example>
    public AccessToken(string value, string tokenType, DateTimeOffset expiration)
        : this(value, expiration, tokenType)
    {
    }

    /// <summary>Raw credential for an authenticated operation. A field keeps it out of property destructuring.</summary>
    /// <example><code>request.Headers.Authorization = new(token.Type, token.Value);</code></example>
    [JsonIgnore, IgnoreDataMember, NonSerialized, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public readonly string Value;

    /// <summary>Gets the HTTP authentication scheme.</summary>
    /// <example><code>var scheme = token.Type;</code></example>
    public string Type { get; }

    /// <summary>Gets the exclusive UTC deadline. The provider normalizes a missing deadline before publication.</summary>
    /// <example><code>var expired = token.ExpiresAt &lt;= clock.GetUtcNow();</code></example>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>Gets the client certificate purpose for an explicitly bound token, otherwise null.</summary>
    /// <example><code>var bound = token.CertificateName != null;</code></example>
    public string CertificateName { get; private init; }

    /// <summary>Gets the specific certificate generation presented to the issuer.</summary>
    /// <example><code>var generation = token.CertificateGeneration;</code></example>
    public long? CertificateGeneration { get; private init; }

    /// <summary>Returns the raw credential for a single operation.</summary>
    /// <example><code>request.Headers.Authorization = new(token.Type, token.Reveal());</code></example>
    public string Reveal() => this.Value;

    /// <summary>Tests whether a pending dispatch uses the identity that acquired this token.</summary>
    /// <example><code>if (!token.TryMatch(lease)) return;</code></example>
    public bool TryMatch(CertificateLease lease) => this.CertificateName is null ||
        (lease != null && lease.Generation == this.CertificateGeneration &&
         string.Equals(this.CertificateName, lease.Name, StringComparison.OrdinalIgnoreCase));

    internal AccessToken ForPublication(DateTimeOffset expiresAt, CertificateLease binding = null) =>
        new(this.Value, expiresAt, this.Type)
        {
            CertificateName = binding?.Name,
            CertificateGeneration = binding?.Generation
        };

    /// <inheritdoc />
    /// <example><code>var redacted = token.ToString();</code></example>
    public override string ToString() => "[REDACTED]";
}

/// <summary>Acquires and manages application credentials by registered purpose.</summary>
/// <example><code>var result = await provider.GetAsync("shipping-token");</code></example>
public interface IAccessTokenProvider
{
    /// <summary>Gets a usable credential, acquiring or renewing it when needed.</summary>
    /// <example><code>var result = await provider.GetAsync("shipping-token", cancellationToken);</code></example>
    Task<Result<AccessToken>> GetAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Requests a fresh acquisition even outside the renewal window.</summary>
    /// <example><code>var result = await provider.RenewAsync("shipping-token");</code></example>
    Task<Result<AccessToken>> RenewAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Retires the current generation, including any outstanding publication.</summary>
    /// <example><code>await provider.InvalidateAsync("shipping-token");</code></example>
    Task<Result> InvalidateAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Rejects the exact token sent in a request. Simulations never change the shared entry.</summary>
    /// <example><code>var replacement = await provider.RejectAsync("shipping-token", sent);</code></example>
    Task<Result<AccessToken>> RejectAsync(string name, AccessToken rejected, bool simulated = false, bool renew = true, CancellationToken cancellationToken = default);
}

/// <summary>Issues a new application credential using a registration's fixed scopes.</summary>
/// <example><code>tokens.Add("shipping-token", t =&gt; t.FromProvider&lt;ShippingTokenSource&gt;());</code></example>
public interface IAccessTokenSource
{
    /// <summary>Obtains a credential on behalf of the application.</summary>
    /// <example><code>var result = await source.AcquireAsync(["shipping.read"], cancellationToken);</code></example>
    Task<Result<AccessToken>> AcquireAsync(IReadOnlyList<string> scopes, CancellationToken cancellationToken = default);
}

/// <summary>Exposes immutable per-registration snapshots without touching the source.</summary>
/// <example><code>var overview = status.GetAll();</code></example>
public interface IAccessTokenStatusProvider
{
    /// <summary>Reads one registration's status.</summary>
    /// <example><code>var status = snapshots.GetStatus("shipping-token");</code></example>
    Result<AccessTokenStatus> GetStatus(string name);

    /// <summary>Reads all registrations in name order.</summary>
    /// <example><code>var statuses = snapshots.GetAll();</code></example>
    Result<IReadOnlyList<AccessTokenStatus>> GetAll();
}

/// <summary>Describes a completed attempt without retaining credential data.</summary>
/// <example><code>var reason = status.History.FirstOrDefault()?.Failure;</code></example>
public sealed record AccessTokenAttempt(
    Guid AttemptId,
    DateTimeOffset StartedAt,
    TimeSpan Duration,
    string Operation,
    string Trigger,
    string Outcome,
    string Failure);

/// <summary>Summarizes current usability, referenced credentials and recent source outcomes for a token purpose.</summary>
/// <example><code>var active = snapshots.GetAll().Value.Where(status =&gt; status.IsUsable);</code></example>
public sealed record AccessTokenStatus(
    string Name,
    bool Enabled,
    bool UsesHttp,
    string Source,
    string State,
    IReadOnlyList<string> Scopes,
    bool IsUsable,
    string CertificateName,
    bool CertificateBound,
    string ClientSecretName,
    IReadOnlyList<string> TrustedCertificateAuthorities,
    bool IgnoreServerCertificateValidation,
    DateTimeOffset? AcquiredAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RenewAt,
    DateTimeOffset? RetryAt,
    string LastFailure,
    IReadOnlyList<AccessTokenAttempt> History,
    bool Required,
    bool BackgroundRenewal,
    string AuthenticationMethod,
    HealthStatus? Health);

/// <summary>Provides explicit exception-based access for callers requiring a token.</summary>
/// <example><code>var token = await provider.GetRequiredAsync("shipping-token");</code></example>
public static class AccessTokenProviderExtensions
{
    /// <summary>Unwraps a normal lookup, throwing a DevKit result exception on failure.</summary>
    /// <example><code>var token = await provider.GetRequiredAsync("shipping-token");</code></example>
    public static async Task<AccessToken> GetRequiredAsync(this IAccessTokenProvider provider, string name, CancellationToken cancellationToken = default) =>
        (await provider.GetAsync(name, cancellationToken).ConfigureAwait(false)).ThrowIfFailed().Value;
}
