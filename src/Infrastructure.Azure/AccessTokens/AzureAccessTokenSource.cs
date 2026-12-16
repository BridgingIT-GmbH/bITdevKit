// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.Azure;

using BridgingIT.DevKit.Common;
using global::Azure.Core;
using AccessToken = BridgingIT.DevKit.Common.AccessToken;

/// <summary>Requests a bearer token for one registration's scopes. Common owns caching and renewal.</summary>
/// <example><code>var result = await new AzureAccessTokenSource(credential).AcquireAsync(["api://shipping/.default"]);</code></example>
public sealed class AzureAccessTokenSource : IAccessTokenSource
{
    private readonly AzureCredentialOptions identity;

    /// <summary>Uses the supplied application credential across all attempts.</summary>
    /// <example><code>var source = new AzureAccessTokenSource(credential);</code></example>
    public AzureAccessTokenSource(TokenCredential credential)
        : this(new AzureCredentialOptions().WithAzureCredential(credential))
    {
    }

    /// <summary>Uses the identity selected for this registration.</summary>
    /// <example><code>var source = new AzureAccessTokenSource(new AzureCredentialOptions().WithManagedIdentity());</code></example>
    public AzureAccessTokenSource(AzureCredentialOptions identity)
    {
        this.identity = identity;
    }

    /// <summary>Calls the selected credential exactly once and preserves its absolute expiration.</summary>
    /// <example><code>var result = await source.AcquireAsync(scopes, cancellationToken);</code></example>
    public Task<Result<AccessToken>> AcquireAsync(IReadOnlyList<string> scopes, CancellationToken cancellationToken = default) =>
        this.AcquireAsync(null, scopes, cancellationToken);

    internal async Task<Result<AccessToken>> AcquireAsync(IServiceProvider services, IReadOnlyList<string> scopes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (scopes is not { Count: > 0 } || scopes.Any(string.IsNullOrWhiteSpace) || this.identity?.Resolve(services) is not { IsSuccess: true } choice)
        {
            return Result<AccessToken>.Failure(new IntegrationError("ConfigurationError", "Azure identity or scopes unavailable.", "AccessTokens", "Acquire"));
        }

        try
        {
            var token = await choice.Value.GetTokenAsync(new TokenRequestContext([.. scopes]), cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token.Token) && token.ExpiresOn != default)
            {
                return Result<AccessToken>.Success(new AccessToken(token.Token, token.ExpiresOn));
            }

            return Result<AccessToken>.Failure(new IntegrationError("CredentialFailure", "Azure token unavailable.", "AccessTokens", "Acquire"));
        }
        catch (Exception exception)
        {
            return Result<AccessToken>.Failure(IntegrationError.FromException(exception, "AccessTokens", "Acquire", cancellationToken));
        }
    }
}
