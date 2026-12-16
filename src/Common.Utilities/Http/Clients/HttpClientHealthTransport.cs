// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>Resolves health destinations exclusively from server-side configuration.</summary>
/// <example><code>var check = await transport.SendAsync("shipping", cancellationToken);</code></example>
public sealed class HttpClientHealthTransport(HttpClientStatusProvider clients, IHttpClientFactory factory) : IHttpClientHealthTransport
{
    private static readonly HttpRequestOptionsKey<CheckTarget> Target = new("bdk.check-target");

    internal static bool IsHealthRequest(HttpRequestMessage request) =>
        request.Options.TryGetValue(Target, out var target) && target.Address == request.RequestUri &&
        target.Method == request.Method && request.Content == null;

    /// <inheritdoc />
    /// <example><code>var names = transport.Names;</code></example>
    public IReadOnlyList<string> Names => clients.Names();

    /// <inheritdoc />
    /// <example><code>var settings = transport.GetOptions("shipping");</code></example>
    public Result<HttpClientHealthOptions> GetOptions(string name) => clients.Find(name) is { } profile
        ? Result<HttpClientHealthOptions>.Success(profile.health with { ExpectedStatusCodes = profile.health.ExpectedStatusCodes?.ToArray() ?? [] })
        : Result<HttpClientHealthOptions>.Failure(Error("NotConfigured"));

    /// <inheritdoc />
    /// <example><code>var response = await transport.SendAsync("shipping", cancellationToken);</code></example>
    public async Task<Result<HttpResponseMessage>> SendAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var profile = clients.Find(name);
        if (string.IsNullOrWhiteSpace(profile?.health.Endpoint)) { return Failure("NotConfigured"); }

        if (!profile.health.Enabled) { return Failure("Disabled"); }

        if (profile.invalid || profile.healthInvalid) { return Failure("ConfigurationError"); }

        try
        {
            using var client = factory.CreateClient(name);
            client.Timeout = Timeout.InfiniteTimeSpan;
            if (!Uri.TryCreate(client.BaseAddress, profile.health.Endpoint, out var destination))
            {
                return Failure("DestinationDenied");
            }

            using var request = new HttpRequestMessage(new HttpMethod(profile.health.Method), destination);
            request.Options.Set(Target, new CheckTarget(destination, request.Method));
            if (!profile.Approve(request, client.BaseAddress)) { return Failure("DestinationDenied"); }

            if (profile.health.AllowAnonymous) { client.DefaultRequestHeaders.Clear(); }

            return Result<HttpResponseMessage>.Success(await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false));
        }
        catch (OutboundRequestException error)
        {
            return Failure(error.Code);
        }
        catch (Exception error)
        {
            return Result<HttpResponseMessage>.Failure(IntegrationError.FromException(error, "HttpClients", "Health", cancellationToken));
        }
    }

    private sealed record CheckTarget(Uri Address, HttpMethod Method);

    private static IntegrationError Error(string code) => new(code, "External API check blocked.", "HttpClients", "Health");

    private static Result<HttpResponseMessage> Failure(string code) => Result<HttpResponseMessage>.Failure(Error(code));
}
