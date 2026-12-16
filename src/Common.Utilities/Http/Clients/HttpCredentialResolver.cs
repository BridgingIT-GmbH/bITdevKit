// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Captures per-operation credentials and leases the current TLS generations for each attempt.</summary>
/// <example><code>client.WithApiKeyFromSecret("shipping-key");</code></example>
public sealed class HttpCredentialResolver : IDisposable
{
    private readonly IServiceProvider services;
    private readonly HttpClientProfile client;
    private readonly bool anonymous;
    private string key;
    private Uri originalUri;
    private AuthenticationHeaderValue basic;
    internal readonly List<CertificateLease> leases = [];
    internal CertificateLease identity;
    internal AccessToken bearer;
    internal IAccessTokenProvider provider;

    internal HttpCredentialResolver(IServiceProvider services, HttpClientProfile client, bool anonymous)
    {
        this.services = services;
        this.client = client;
        this.anonymous = anonymous;
    }

    internal async Task ResolveAsync(HttpRequestMessage request, CancellationToken token)
    {
        var auth = this.client.auth;
        if (auth.key is { Location: ApiKeyLocation.Query } query && HasParameter(request.RequestUri, query.Name))
        {
            throw new OutboundRequestException("ConfigurationError");
        }

        if (this.anonymous)
        {
            request.Headers.Clear();
            return;
        }

        if ((auth.authorization != null && request.Headers.Contains("Authorization")) ||
            (auth.key is { Location: ApiKeyLocation.Header } header && request.Headers.Contains(header.Name)) ||
            (this.client.sharedSecret && this.client.requireAuthentication && !request.Headers.Contains("X-Bdk-Broadcast-Key")))
        {
            throw new OutboundRequestException("ConfigurationError");
        }

        if (auth.key != null)
        {
            this.key = await this.ReadAsync(auth.key.Value, token).ConfigureAwait(false);
            if (this.key.Any(c => c is '\r' or '\n' or '\0'))
            {
                throw new OutboundRequestException("CredentialFailure");
            }
        }

        if (auth.authorization?.Password is { } password)
        {
            var value = await this.ReadAsync(password, token).ConfigureAwait(false);
            this.basic = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{auth.authorization.User}:{value}")));
        }
        else if (auth.authorization?.Token is { } name && !this.client.disabledBearer)
        {
            this.provider = this.services.GetRequiredService<IAccessTokenProvider>();
            this.bearer = Require(await this.provider.GetAsync(name, token).ConfigureAwait(false));
        }
    }

    internal async Task PrepareAsync(HttpRequestMessage request, CancellationToken token)
    {
        this.Release();
        var auth = this.client.auth;
        if (!this.client.bypass)
        {
            foreach (var root in this.client.roots)
            {
                var lease = await this.LeaseAsync(root, token).ConfigureAwait(false);
                if (lease.Certificate.Extensions.OfType<System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension>()
                    .FirstOrDefault()?.CertificateAuthority != true)
                {
                    throw new OutboundRequestException("CredentialFailure");
                }
            }
        }

        if (this.anonymous) { return; }

        if (auth.certificate != null)
        {
            this.identity = await this.LeaseAsync(auth.certificate, token).ConfigureAwait(false);
            if (!this.identity.HasPrivateKey) { throw new OutboundRequestException("CredentialFailure"); }
        }

        if (this.bearer != null)
        {
            if (!this.bearer.TryMatch(this.identity) || this.bearer.ExpiresAt <= this.client.time.GetUtcNow())
            {
                this.bearer = Require(await this.provider.GetAsync(auth.authorization.Token, token).ConfigureAwait(false));
                if (!this.bearer.TryMatch(this.identity) && this.identity != null)
                {
                    this.leases.Remove(this.identity);
                    this.identity.Dispose();
                    this.identity = await this.LeaseAsync(auth.certificate, token).ConfigureAwait(false);
                    if (!this.identity.HasPrivateKey) { throw new OutboundRequestException("CredentialFailure"); }
                }
            }

            if (!this.bearer.TryMatch(this.identity) || this.bearer.ExpiresAt <= this.client.time.GetUtcNow() ||
                !string.Equals(this.bearer.Type, "Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(this.bearer.Value))
            {
                throw new OutboundRequestException("CredentialFailure");
            }

            request.Headers.Authorization = new AuthenticationHeaderValue(this.bearer.Type, this.bearer.Value);
        }
        else if (this.basic != null)
        {
            request.Headers.Authorization = this.basic;
        }

        if (auth.key is { Location: ApiKeyLocation.Header } header && !request.Headers.TryAddWithoutValidation(header.Name, this.key))
        {
            throw new OutboundRequestException("ConfigurationError");
        }
    }

    internal void ApplyQuery(HttpRequestMessage request)
    {
        if (this.anonymous || this.client.auth.key is not { Location: ApiKeyLocation.Query } query)
        {
            return;
        }

        // Only the transport needs the credential. Leave the existing query and fragment encoded as supplied.
        this.originalUri = request.RequestUri;
        var separator = this.originalUri.Query.Length == 0 ? "?" : "&";
        var target = this.originalUri.GetLeftPart(UriPartial.Query) + separator + query.Name + "=" +
            Uri.EscapeDataString(this.key) + this.originalUri.Fragment;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri))
        {
            throw new OutboundRequestException("CredentialFailure");
        }

        request.RequestUri = uri;
    }

    private static bool HasParameter(Uri uri, string name)
    {
        var query = uri.Query.AsSpan();
        if (query.IsEmpty) { return false; }

        query = query[1..];
        foreach (var range in query.Split('&'))
        {
            var pair = query[range];
            var index = pair.IndexOf('=');
            var key = index < 0 ? pair : pair[..index];
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                (key.Contains('%') && Uri.UnescapeDataString(key).Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    internal async ValueTask VerifyBindingAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (this.leases.Count == 0 && this.bearer == null) { return; }

        var snapshots = this.services.GetService<ICertificateStatusProvider>();
        if (this.bearer?.ExpiresAt <= this.client.time.GetUtcNow() || !this.IsCurrent(snapshots))
        {
            // A rotation may complete while acquiring another credential or inside a latency simulation.
            this.Clear(request);
            await this.PrepareAsync(request, token).ConfigureAwait(false);
            if (!this.IsCurrent(snapshots)) { throw new OutboundRequestException("CredentialFailure"); }
        }
    }

    private bool IsCurrent(ICertificateStatusProvider snapshots) =>
        (this.bearer == null || this.bearer.TryMatch(this.identity)) && (snapshots == null || this.leases.All(lease =>
        {
            var status = snapshots.GetStatus(lease.Name);
            return status.IsSuccess && status.Value.IsAvailable && status.Value.Generation == lease.Generation;
        }));

    internal void Clear(HttpRequestMessage request)
    {
        if (this.client.auth.authorization != null) { request.Headers.Authorization = null; }

        if (this.client.auth.key is { Location: ApiKeyLocation.Header } header) { request.Headers.Remove(header.Name); }

        if (this.originalUri != null)
        {
            request.RequestUri = this.originalUri;
            this.originalUri = null;
        }

        this.Release();
    }

    /// <summary>Releases all certificate references that were not transferred to a connection pool.</summary>
    /// <example><code>credentials.Dispose();</code></example>
    public void Dispose() => this.Release();

    private void Release()
    {
        foreach (var lease in this.leases) { lease.Dispose(); }

        this.leases.Clear();
        this.identity = null;
    }

    private async Task<CertificateLease> LeaseAsync(string name, CancellationToken token)
    {
        var certificates = this.services.GetRequiredService<ICertificateProvider>();
        var lease = Require(await certificates.GetAsync(name, token).ConfigureAwait(false));
        this.leases.Add(lease);
        return lease;
    }

    private async Task<string> ReadAsync(HttpAuthenticationOptions.Credential credential, CancellationToken token)
    {
        var value = credential.Secret != null
            ? Require(await this.services.GetRequiredService<ISecretProvider>().GetAsync(credential.Secret, token).ConfigureAwait(false), true).Reveal()
            : credential.Source?[credential.Path] ?? credential.Literal;
        if (value == null || (this.client.requireAuthentication && string.IsNullOrWhiteSpace(value)))
        {
            throw new OutboundRequestException(credential.Secret == null ? "CredentialFailure" : "SecretUnavailable");
        }

        return value;
    }

    private static T Require<T>(Result<T> result, bool secret = false) where T : class
    {
        if (result.IsSuccess && result.Value != null) { return result.Value; }

        var code = result.Errors.OfType<IntegrationError>().FirstOrDefault()?.Code;
        throw new OutboundRequestException(code switch
        {
            "SecretsNotReady" or "CircularDependency" => code,
            _ when secret || code?.StartsWith("Secret", StringComparison.Ordinal) == true => "SecretUnavailable",
            _ => "CredentialFailure"
        });
    }
}
