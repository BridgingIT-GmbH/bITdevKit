// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

/// <summary>Acquires a machine credential using exactly one configured authentication method.</summary>
/// <example><code>token.WithAuthority(issuer).WithClientId("client").WithClientSecretFromSecrets("client-secret");</code></example>
public static class ClientCredentialsSource
{
    internal static async Task<Result<AccessToken>> AcquireAsync(
        AccessTokenRegistration registration, IServiceProvider services, OAuthDiscovery discovery, TimeProvider clock, CancellationToken cancellationToken)
    {
        var secret = registration.Credential?.Invoke(services);
        if (registration.SecretName != null)
        {
            var lookup = await services.GetRequiredService<ISecretProvider>().GetAsync(registration.SecretName, cancellationToken).ConfigureAwait(false);
            if (lookup.IsFailure)
            {
                return TokenSources.Failure(TokenSources.DependencyError(lookup, "SecretUnavailable"));
            }

            secret = lookup.Value.Reveal();
        }

        if (registration.CertificateName == null && (secret == null || (!registration.AllowEmptyClientSecret && string.IsNullOrWhiteSpace(secret))))
        {
            return TokenSources.Failure(registration.SecretName != null ? "SecretUnavailable" : "CredentialFailure");
        }

        var roots = new List<CertificateLease>();
        CertificateLease identity = null;
        try
        {
            if (registration.CertificateName != null || registration.Roots.Count != 0)
            {
                var certificates = services.GetRequiredService<ICertificateProvider>();
                foreach (var name in registration.Roots.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
                {
                    var root = await certificates.GetAsync(name, cancellationToken).ConfigureAwait(false);
                    if (root.IsFailure)
                    {
                        return TokenSources.Failure(TokenSources.DependencyError(root, "CertificateUnavailable"));
                    }

                    roots.Add(root.Value);
                }

                if (registration.CertificateName != null)
                {
                    var certificate = await certificates.GetAsync(registration.CertificateName, cancellationToken).ConfigureAwait(false);
                    if (certificate.IsFailure)
                    {
                        return TokenSources.Failure(TokenSources.DependencyError(certificate, "CertificateUnavailable"));
                    }

                    identity = certificate.Value;
                    if (!identity.HasPrivateKey)
                    {
                        return TokenSources.Failure("CertificateUnavailable");
                    }
                }
            }

            var endpoint = await discovery.ResolveEndpointAsync(registration, roots, cancellationToken).ConfigureAwait(false);
            if (endpoint.IsFailure)
            {
                return Result<AccessToken>.Failure(endpoint);
            }

            return await SendAsync(registration, endpoint.Value, secret, roots, identity, clock, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return TokenSources.Failure("InvalidResponse");
        }
        finally
        {
            identity?.Dispose();
            foreach (var root in roots)
            {
                root.Dispose();
            }
        }
    }

    private static async Task<Result<AccessToken>> SendAsync(AccessTokenRegistration registration, Uri endpoint, string secret,
        IReadOnlyList<CertificateLease> roots, CertificateLease identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint).ForIntegration(RequestPurpose.Token);
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        if (registration.Scopes.Count > 0)
        {
            form["scope"] = string.Join(' ', registration.Scopes);
        }

        if (registration.Method == "client_secret_basic")
        {
            var credentials = WebUtility.UrlEncode(registration.ClientId) + ":" + WebUtility.UrlEncode(secret);
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(credentials)));
        }
        else
        {
            form["client_id"] = registration.ClientId;
            if (registration.Method == "client_secret_post")
            {
                form["client_secret"] = secret;
            }
            else if (registration.Method == "private_key_jwt")
            {
                form["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
                form["client_assertion"] = CreateAssertion(identity.Certificate, registration.ClientId, endpoint, clock.GetUtcNow());
            }
        }

        request.Content = new FormUrlEncodedContent(form);
        using var client = OAuthDiscovery.CreateClient(registration, roots, registration.Method == "tls_client_auth" ? identity : null);
        var issuedAt = clock.GetUtcNow();
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return TokenSources.Failure("RemoteRejection");
        }

        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var document = JsonSerializer.Deserialize<TokenResponse>(data);
        if (document == null || string.IsNullOrWhiteSpace(document.Value) ||
            !string.Equals(document.Type, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            return TokenSources.Failure("UnusableToken");
        }

        var lifetime = document.ExpiresIn is { } seconds ? TimeSpan.FromSeconds(seconds) : registration.Lifetime;
        if (!lifetime.HasValue || lifetime <= TimeSpan.Zero)
        {
            return TokenSources.Failure("InvalidExpiry");
        }

        var token = new AccessToken(document.Value, issuedAt + lifetime.Value);
        return registration.CertificateBound ? token.ForPublication(token.ExpiresAt, identity) : token;
    }

    private static string CreateAssertion(X509Certificate2 certificate, string clientId, Uri endpoint, DateTimeOffset issuedAt)
    {
        using var ec = certificate.GetECDsaPrivateKey();
        var credentials = ec == null
            ? new X509SigningCredentials(certificate, SecurityAlgorithms.RsaSha256)
            : new SigningCredentials(new ECDsaSecurityKey(ec) { KeyId = certificate.Thumbprint }, ec.KeySize switch
            {
                256 => SecurityAlgorithms.EcdsaSha256,
                384 => SecurityAlgorithms.EcdsaSha384,
                521 => SecurityAlgorithms.EcdsaSha512,
                _ => throw new NotSupportedException()
            });
        // The leased signing key must not outlive this attempt in a global signature cache.
        credentials.CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false };
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, clientId),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new Claim(JwtRegisteredClaimNames.Iat, issuedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64)
        };
        var jwt = new JwtSecurityToken(clientId, endpoint.AbsoluteUri, claims, issuedAt.UtcDateTime,
            issuedAt.AddMinutes(5).UtcDateTime, credentials);
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string Value,
        [property: JsonPropertyName("token_type")] string Type,
        [property: JsonPropertyName("expires_in"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] int? ExpiresIn);
}
