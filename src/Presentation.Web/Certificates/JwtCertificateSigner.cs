// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

/// <summary>Signs tokens with an operation-scoped private key and retains only public verification material.</summary>
/// <example><code>var result = await services.GetRequiredService&lt;JwtCertificateSigner&gt;().SignAsync(descriptor);</code></example>
public sealed class JwtCertificateSigner
{
    private readonly Lock sync = new();
    private readonly Dictionary<string, VerificationKey> previous = new(StringComparer.Ordinal);
    private readonly HashSet<string> revoked = new(StringComparer.Ordinal);
    private readonly ICertificateProvider provider;
    private readonly ICertificateStatusProvider status;
    private readonly TimeProvider clock;
    private readonly string name;
    private readonly TimeSpan overlap;
    private readonly IReadOnlyDictionary<string, DateTimeOffset> history;
    private VerificationKey active;

    internal JwtCertificateSigner(IServiceProvider services, string name, TimeSpan overlap, IReadOnlyDictionary<string, DateTimeOffset> history)
    {
        this.provider = services.GetService<ICertificateProvider>();
        this.status = services.GetService<ICertificateStatusProvider>();
        this.clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
        this.name = name;
        this.overlap = overlap;
        this.history = history;
    }

    /// <summary>Creates a signed JWT without attaching private material to the caller's descriptor.</summary>
    /// <example><code>var token = await signer.SignAsync(new SecurityTokenDescriptor { Issuer = issuer, Audience = audience });</code></example>
    public async Task<Result<string>> SignAsync(SecurityTokenDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var lease = await this.AcquireCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (lease?.HasPrivateKey == true && this.Observe(lease) is not null)
            {
                using var privateKey = lease.Certificate.GetRSAPrivateKey() ?? (AsymmetricAlgorithm)lease.Certificate.GetECDsaPrivateKey();
                var (key, algorithm) = privateKey switch
                {
                    RSA rsa => ((SecurityKey)new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256),
                    ECDsa ec => (new ECDsaSecurityKey(ec), ec.KeySize switch
                    {
                        256 => SecurityAlgorithms.EcdsaSha256,
                        384 => SecurityAlgorithms.EcdsaSha384,
                        521 => SecurityAlgorithms.EcdsaSha512,
                        _ => throw new CryptographicException()
                    }),
                    _ => throw new CryptographicException()
                };
                key.KeyId = lease.Thumbprint;
                key.CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false };
                var token = new SecurityTokenDescriptor
                {
                    SigningCredentials = new SigningCredentials(key, algorithm),
                    IncludeKeyIdInHeader = true,
                    Subject = descriptor.Subject,
                    Claims = descriptor.Claims,
                    Issuer = descriptor.Issuer,
                    Audience = descriptor.Audience,
                    Expires = descriptor.Expires,
                    IssuedAt = descriptor.IssuedAt,
                    NotBefore = descriptor.NotBefore,
                    TokenType = descriptor.TokenType,
                    AdditionalHeaderClaims = descriptor.AdditionalHeaderClaims,
                    AdditionalInnerHeaderClaims = descriptor.AdditionalInnerHeaderClaims,
                    EncryptingCredentials = descriptor.EncryptingCredentials,
                    CompressionAlgorithm = descriptor.CompressionAlgorithm
                };
                foreach (var audience in descriptor.Audiences)
                {
                    token.Audiences.Add(audience);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return Result<string>.Success(new JsonWebTokenHandler().CreateToken(token));
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Provider and token handler exceptions can include private material or claims.
        }

        return Result<string>.Failure(new IntegrationError("SigningFailed", "The JWT could not be signed."));
    }

    /// <summary>Immediately rejects a known revoked key ID for signing and verification in this scheme.</summary>
    /// <example><code>signer.Revoke(revokedThumbprint);</code></example>
    public void Revoke(string kid)
    {
        lock (this.sync)
        {
            this.revoked.Add(kid);
            this.previous.Remove(kid);
            if (this.active?.Key.KeyId == kid)
            {
                this.active = null;
            }
        }
    }

    internal void ConfigureVerification(JwtBearerOptions options)
    {
        var manager = new VerificationManager(this, options.ConfigurationManager) { UseLastKnownGoodConfiguration = false };
        // JwtBearerHandler copies its manager onto the validation parameters. Direct token validation uses the parameters alone.
        options.ConfigurationManager = manager;
        options.TokenValidationParameters.ConfigurationManager = manager;
        options.TokenValidationParameters.IssuerSigningKeyResolverUsingConfiguration =
            (_, _, kid, _, configuration) => this.Resolve(kid, configuration as VerificationConfiguration);
    }

    private async Task<VerificationConfiguration> PrepareAsync(string issuer, CancellationToken cancellationToken)
    {
        var keys = new VerificationConfiguration { Issuer = issuer };
        if (this.provider is null)
        {
            return keys;
        }

        foreach (var (name, cutoff) in this.history)
        {
            if (this.clock.GetUtcNow() >= cutoff)
            {
                continue;
            }

            var result = await this.provider.GetAsync(name, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                using var lease = result.Value;
                var until = lease.ExpiresAt < cutoff ? lease.ExpiresAt : cutoff;
                if (this.clock.GetUtcNow() < until)
                {
                    keys.Historical.Add(new(PublicKey(lease), lease.Generation, until));
                }
            }
        }

        using var current = await this.AcquireCurrentAsync(cancellationToken).ConfigureAwait(false);
        keys.Current = current is null ? null : this.Observe(current);
        return keys;
    }

    private IEnumerable<SecurityKey> Resolve(string kid, VerificationConfiguration keys)
    {
        if (string.IsNullOrWhiteSpace(kid) || keys is null)
        {
            return [];
        }

        lock (this.sync)
        {
            var now = this.clock.GetUtcNow();
            if (this.revoked.Contains(kid))
            {
                return [];
            }

            if (keys.Current?.KeyId == kid && this.active?.Key == keys.Current && this.active.Until > now)
            {
                return [keys.Current];
            }

            if (this.previous.TryGetValue(kid, out var previous) && previous.Until > now)
            {
                return [previous.Key];
            }

            foreach (var historical in keys.Historical)
            {
                if (historical.Key.KeyId == kid && historical.Until > now)
                {
                    return [historical.Key];
                }
            }

            return [];
        }
    }

    private async Task<CertificateLease> AcquireCurrentAsync(CancellationToken cancellationToken)
    {
        if (this.provider is null)
        {
            return null;
        }

        var result = await this.provider.GetAsync(this.name, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            return result.Value;
        }

        if (this.status?.GetStatus(this.name) is { IsSuccess: true, Value: { } state } &&
            state.ValidationFailures.Contains("Revoked") && state.Thumbprint is not null)
        {
            this.Revoke(state.Thumbprint);
        }

        return null;
    }

    private SecurityKey Observe(CertificateLease lease)
    {
        lock (this.sync)
        {
            var now = this.clock.GetUtcNow();
            if (lease.ExpiresAt <= now || this.revoked.Contains(lease.Thumbprint) || this.active?.Generation > lease.Generation)
            {
                return null;
            }

            if (this.active?.Key.KeyId != lease.Thumbprint)
            {
                if (this.active is { } old && this.overlap > TimeSpan.Zero)
                {
                    var replacedAt = this.ReplacementTime(old.Generation, now);
                    if (replacedAt is { } start)
                    {
                        var cutoff = start + this.overlap;
                        this.previous[old.Key.KeyId] = old with { Until = cutoff < old.Until ? cutoff : old.Until };
                    }
                }

                this.previous.Remove(lease.Thumbprint);
                this.active = new(PublicKey(lease), lease.Generation, lease.ExpiresAt);
            }
            else if (this.active.Generation != lease.Generation)
            {
                this.active = this.active with { Generation = lease.Generation };
            }

            foreach (var expired in this.previous.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToArray())
            {
                this.previous.Remove(expired);
            }

            return this.active.Key;
        }
    }

    private DateTimeOffset? ReplacementTime(long generation, DateTimeOffset observedAt)
    {
        if (this.status?.GetStatus(this.name) is not { IsSuccess: true, Value: { } snapshot })
        {
            return observedAt;
        }

        // Several replacements can happen between JWT operations. Never restart the first key's window
        // at the last replacement, or accept it if that first rotation has fallen out of the history.
        var changes = snapshot.Generation - generation;
        if (changes == 1)
        {
            return snapshot.LastReplacedAt;
        }

        var rotations = snapshot.History.Where(attempt => attempt.Outcome == "Rotated").ToArray();
        return changes > 0 && changes <= rotations.Length ? rotations[rotations.Length - changes].CompletedAt : null;
    }

    private static SecurityKey PublicKey(CertificateLease lease)
    {
        using var rsa = lease.Certificate.GetRSAPublicKey();
        if (rsa is not null)
        {
            return new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = lease.Thumbprint };
        }

        using var ec = lease.Certificate.GetECDsaPublicKey() ?? throw new CryptographicException();
        var key = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(new ECDsaSecurityKey(ec));
        return new JsonWebKey { KeyId = lease.Thumbprint, Kty = key.Kty, Crv = key.Crv, X = key.X, Y = key.Y };
    }

    // IdentityModel awaits the configuration before invoking its synchronous signature resolver.
    private sealed class VerificationManager(JwtCertificateSigner signer, IConfigurationManager<OpenIdConnectConfiguration> source)
        : BaseConfigurationManager, IConfigurationManager<OpenIdConnectConfiguration>
    {
        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancellationToken) =>
            source?.GetConfigurationAsync(cancellationToken) ?? Task.FromResult(new OpenIdConnectConfiguration());

        public override async Task<BaseConfiguration> GetBaseConfigurationAsync(CancellationToken cancel)
        {
            var configuration = await this.GetConfigurationAsync(cancel).ConfigureAwait(false);
            return await signer.PrepareAsync(configuration.Issuer, cancel).ConfigureAwait(false);
        }

        public override void RequestRefresh() => source?.RequestRefresh();
    }

    private sealed class VerificationConfiguration : BaseConfiguration
    {
        public SecurityKey Current;

        public readonly List<VerificationKey> Historical = [];
    }

    private sealed record VerificationKey(SecurityKey Key, long Generation, DateTimeOffset Until);
}
