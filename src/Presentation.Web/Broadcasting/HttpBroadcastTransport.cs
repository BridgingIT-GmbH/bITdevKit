// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Sends broadcast envelopes directly to registered node receiver addresses over HTTP.</summary>
/// <example><code>services.AddHttpClient(HttpBroadcastTransport.ClientName).Configure(c => c.WithAccessToken("orders"));</code></example>
public sealed class HttpBroadcastTransport(
    IHttpClientFactory clientFactory,
    BroadcastingHttpOptions options,
    IServiceProvider services,
    TimeProvider timeProvider,
    HttpClientStatusProvider clients = null,
    ILogger<HttpBroadcastTransport> logger = null
) : IBroadcastTransport
{
    /// <summary>Gets the named HTTP client used for direct broadcast delivery.</summary>
    /// <example><code>services.AddHttpClient(HttpBroadcastTransport.ClientName);</code></example>
    public const string ClientName = "BridgingIT.DevKit.Broadcasting";

    /// <inheritdoc />
    /// <example><code>var result = await transport.SendAsync(peer, envelope, cancellationToken);</code></example>
    public async Task<BroadcastNodeDeliveryResult> SendAsync(
        BroadcastNodeRegistration target,
        BroadcastEnvelope envelope,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destination = target.AdvertisedAddress;
        if (!ConfiguredBroadcastNodeAddressResolver.IsValidAddress(destination))
        {
            return new(target.NodeIdentity, BroadcastDeliveryOutcome.Unreachable, "No valid receiver address is registered.");
        }

        var remaining = envelope.ExpiresUtc - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return new(target.NodeIdentity, BroadcastDeliveryOutcome.Expired);
        }

        if (options.HasPolicyConflict)
        {
            return this.LocalFailure(target, "Conflicting receiver policies");
        }

        using var lifetime = new CancellationDeadline(remaining, timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Post, destination)
        {
            Content = JsonContent.Create(envelope),
        };
        request.Headers.TryAddWithoutValidation("X-Bdk-Broadcast-Id", envelope.BroadcastId.ToString("D"));
        if (!string.IsNullOrWhiteSpace(envelope.CorrelationId))
        {
            request.Headers.TryAddWithoutValidation(CorrelationId.HeaderName, envelope.CorrelationId);
        }

        try
        {
            await using var scope = services.CreateAsyncScope();
            var policy = scope.ServiceProvider.GetService<IBroadcastPeerTrustPolicy>();
            if (policy != null)
            {
                var approval = await policy.ApproveAsync(target, destination, token).ConfigureAwait(false);
                if (approval.IsFailure)
                {
                    return this.LocalFailure(target, "Peer denied");
                }
            }

            using var client = clientFactory.CreateClient(ClientName);
            request.ForBroadcasting(destinationApproved: policy != null).WithWriteRetries(false);
            if (clients?.Approve(ClientName, request, client) != true)
            {
                return this.LocalFailure(target, "Client configuration or destination denied");
            }

            if (options.SharedSecretEnabled)
            {
                var secret = await options.ReadSharedSecretAsync(scope.ServiceProvider, clients.RequiresAuthentication(ClientName), token).ConfigureAwait(false);
                if (secret == null)
                {
                    return this.LocalFailure(target, "Shared secret unavailable");
                }

                request.Headers.Add(SharedSecretBroadcastHttpReceiverPolicy.HeaderName,
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)));
            }

            token.ThrowIfCancellationRequested();
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 || response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return FromStatusCode(target.NodeIdentity, response.StatusCode);
            }

            try
            {
                var result = await response.Content.ReadFromJsonAsync<BroadcastNodeDeliveryResult>(token).ConfigureAwait(false);
                return result ?? FromStatusCode(target.NodeIdentity, response.StatusCode);
            }
            catch (JsonException)
            {
                return FromStatusCode(target.NodeIdentity, response.StatusCode);
            }
        }
        catch (OutboundRequestException exception)
        {
            return this.LocalFailure(target, exception.Code);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(target.NodeIdentity, BroadcastDeliveryOutcome.TimedOut) { IsLocalFailure = !request.WasDispatched() };
        }
        catch (OperationCanceledException) when (!request.WasDispatched())
        {
            throw new BroadcastPreparationCanceledException(cancellationToken);
        }
        catch (Exception) when (!request.WasDispatched() && !cancellationToken.IsCancellationRequested)
        {
            return this.LocalFailure(target, "Peer approval or credential lookup failed");
        }
        catch (HttpRequestException)
        {
            return new(target.NodeIdentity, BroadcastDeliveryOutcome.Unreachable);
        }
    }

    private BroadcastNodeDeliveryResult LocalFailure(BroadcastNodeRegistration target, string reason)
    {
        logger?.LogWarning("[{LogKey}] Broadcast dispatch blocked (nodeIdentity={NodeIdentity}, reason={Reason})",
            "UTL", target.NodeIdentity, reason);
        return new(target.NodeIdentity, BroadcastDeliveryOutcome.Failed, reason) { IsLocalFailure = true };
    }

    private static BroadcastNodeDeliveryResult FromStatusCode(
        string nodeIdentity,
        HttpStatusCode statusCode
    ) =>
        new(
            nodeIdentity,
            (int)statusCode switch
            {
                StatusCodes.Status401Unauthorized
                or StatusCodes.Status403Forbidden
                or StatusCodes.Status413PayloadTooLarge => BroadcastDeliveryOutcome.Rejected,
                >= 500 => BroadcastDeliveryOutcome.Failed,
                _ => BroadcastDeliveryOutcome.Rejected,
            },
            $"Receiver returned HTTP {(int)statusCode}."
        );
}
