// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Runs a single selected source in a fresh dependency injection scope.</summary>
/// <example><code>var result = await provider.GetAsync("shipping");</code></example>
public sealed class TokenSources(IServiceScopeFactory scopeFactory, TimeProvider clock, OAuthDiscovery discovery)
{
    internal async Task<Result<AccessToken>> AcquireAsync(AccessTokenRegistration registration, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Result<AccessToken> result;
        if (registration.IsOAuth)
        {
            result = await ClientCredentialsSource.AcquireAsync(registration, services, discovery, clock, cancellationToken).ConfigureAwait(false);
        }
        else if (registration.Source == "Configuration")
        {
            result = new AccessToken(registration.Credential(services), registration.FixedExpiry.Value, registration.TokenType);
        }
        else
        {
            result = registration.Factory != null
                ? await registration.Factory(services, registration.Scopes, cancellationToken).ConfigureAwait(false)
                : await ((IAccessTokenSource)services.GetRequiredService(registration.Provider)).AcquireAsync(registration.Scopes, cancellationToken).ConfigureAwait(false);

            if (result.IsFailure)
            {
                return Failure(DependencyError(result, "SourceFailure"));
            }
        }

        if (result.IsFailure)
        {
            return result;
        }

        var token = result.Value;
        if (string.IsNullOrWhiteSpace(token?.Value) || token.Value.Any(c => c <= ' ' || c >= 127) ||
            string.IsNullOrWhiteSpace(token.Type) || !token.Type.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return Failure("UnusableToken");
        }

        var now = clock.GetUtcNow();
        var expiresAt = token.ExpiresAt;
        if (expiresAt == default && registration.Source != "Configuration" && registration.Lifetime.HasValue)
        {
            expiresAt = now + registration.Lifetime.Value;
        }

        if (expiresAt <= now)
        {
            return Failure(expiresAt == default ? "InvalidExpiry" : "Expired");
        }

        // A distinct object identifies each publication even when a factory reuses an SDK token object.
        return token.CertificateName == null ? token.ForPublication(expiresAt) : token;
    }

    internal static string DependencyError(IResult result, string fallback)
    {
        return result.Errors.OfType<IntegrationError>().FirstOrDefault()?.Code switch
        {
            "CircularDependency" => "CircularDependency",
            "SecretsNotReady" => "SecretsNotReady",
            "SecretUnavailable" => "SecretUnavailable",
            "Timeout" => "Timeout",
            "RemoteRejection" => "RemoteRejection",
            _ => fallback
        };
    }

    internal static IntegrationError Error(string code) =>
        new(code, "The requested application credential is unavailable.", "AccessTokens", "Acquire");

    internal static Result<AccessToken> Failure(string code) => Result<AccessToken>.Failure(Error(code));
}
