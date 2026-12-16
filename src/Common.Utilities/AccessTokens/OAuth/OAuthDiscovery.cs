// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Caches validated issuer metadata independently from credentials and registration-specific approval.</summary>
/// <example><code>token.WithAuthority("https://id.example.com/tenant");</code></example>
public sealed class OAuthDiscovery(TimeProvider clock)
{
    private readonly ConcurrentDictionary<CacheKey, Slot> cache = new();

    internal async Task<Result<Uri>> ResolveEndpointAsync(
        AccessTokenRegistration registration, IReadOnlyList<CertificateLease> roots, CancellationToken cancellationToken)
    {
        if (registration.Issuer == null)
        {
            return registration.Endpoint;
        }

        // Keep one slot per policy. Generation changes retire metadata without growing the dictionary.
        var key = new CacheKey(registration.Issuer, registration.OAuthDiscovery, registration.Bypass,
            JsonSerializer.Serialize(roots.Select(root => root.Name)));
        var slot = this.cache.GetOrAdd(key, _ => new Slot());
        var generations = roots.Select(root => root.Generation).ToArray();
        Task<Metadata> pending;
        lock (slot)
        {
            if (slot.Pending == null || !slot.Generations.SequenceEqual(generations) ||
                (slot.Pending.IsCompleted && (slot.ExpiresAt <= clock.GetUtcNow() || !slot.Pending.IsCompletedSuccessfully)))
            {
                slot.Generations = generations;
                slot.ExpiresAt = default;
                slot.Pending = this.FetchAsync(registration, roots, slot, generations, cancellationToken);
            }

            pending = slot.Pending;
        }

        var metadata = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (metadata == null)
        {
            return Result<Uri>.Failure(TokenSources.Error("InvalidDiscovery"));
        }

        if (!OriginPolicy.Approve(metadata.Endpoint, registration.Endpoint, registration.Origins,
            registration.RequireHttps || registration.Method == "tls_client_auth"))
        {
            return Result<Uri>.Failure(TokenSources.Error("DestinationDenied"));
        }

        if (metadata.Methods != null && !metadata.Methods.Contains(registration.Method, StringComparer.Ordinal))
        {
            return Result<Uri>.Failure(TokenSources.Error("MethodNotSupported"));
        }

        return metadata.Endpoint;
    }

    internal static HttpClient CreateClient(AccessTokenRegistration registration, IReadOnlyList<CertificateLease> roots, CertificateLease client = null)
    {
        // A short-lived isolated handler holds no credentials, cookies or redirected requests for another attempt.
        var handler = CertificateTransport.CreateHandler(roots.Select(root => root.Certificate), client?.Certificate, registration.Bypass);
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024 };
    }

    private async Task<Metadata> FetchAsync(
        AccessTokenRegistration registration, IReadOnlyList<CertificateLease> roots, Slot slot, long[] generations, CancellationToken cancellationToken)
    {
        var address = registration.OAuthDiscovery
            ? registration.Endpoint.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-authorization-server" + registration.Endpoint.AbsolutePath.TrimEnd('/')
            : registration.Issuer.TrimEnd('/') + "/.well-known/openid-configuration";
        using var request = new HttpRequestMessage(HttpMethod.Get, address).ForIntegration(RequestPurpose.Discovery);
        using var client = CreateClient(registration, roots);
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var document = JsonSerializer.Deserialize<Document>(content);
        if (document?.Issuer != registration.Issuer || !Uri.TryCreate(document.TokenEndpoint, UriKind.Absolute, out var endpoint) ||
            !OriginPolicy.IsValid(endpoint) || endpoint.Fragment.Length > 0)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var cacheControl = response.Headers.CacheControl;
        var expires = cacheControl is { NoCache: true } or { NoStore: true } ? now :
            cacheControl?.MaxAge is { } age ? now + age - (response.Headers.Age ?? TimeSpan.Zero) :
            response.Content.Headers.Expires ?? now.AddHours(1);

        lock (slot)
        {
            if (ReferenceEquals(generations, slot.Generations))
            {
                slot.ExpiresAt = expires;
            }
        }

        return new Metadata(endpoint, document.Methods);
    }

    private sealed record CacheKey(string Issuer, bool OAuth, bool Bypass, string Roots);

    private sealed record Metadata(Uri Endpoint, string[] Methods);

    private sealed record Document(
        [property: JsonPropertyName("issuer")] string Issuer,
        [property: JsonPropertyName("token_endpoint")] string TokenEndpoint,
        [property: JsonPropertyName("token_endpoint_auth_methods_supported")] string[] Methods);

    private sealed class Slot
    {
        public long[] Generations;
        public Task<Metadata> Pending;
        public DateTimeOffset ExpiresAt;
    }
}
