// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web;

using System.Net;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using IResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Configures the internal Broadcasting receiver endpoint group.</summary>
/// <example><code>var options = new BroadcastingEndpointsOptions(httpOptions);</code></example>
public sealed class BroadcastingEndpointsOptions : EndpointsOptionsBase
{
    /// <summary>Initializes endpoint defaults isolated from application fallback authorization.</summary>
    /// <example><code>var options = new BroadcastingEndpointsOptions(httpOptions);</code></example>
    public BroadcastingEndpointsOptions(BroadcastingHttpOptions httpOptions)
    {
        this.GroupPath = httpOptions.ReceiverRoute;
        this.GroupTag = "_bdk.Broadcasting";
        this.AllowAnonymous = true;
        this.ExcludeFromDescription = true;
    }
}

/// <summary>Maps the internal HTTP broadcast receiver.</summary>
/// <example><code>app.MapEndpoints();</code></example>
public sealed class BroadcastingEndpoints(
    BroadcastingOptions broadcastingOptions,
    BroadcastingHttpOptions httpOptions,
    IBroadcastReceiver receiver,
    IMetricsService metrics = null,
    ILogger<BroadcastingEndpoints> logger = null
) : EndpointsBase
{
    private readonly BroadcastingEndpointsOptions endpointOptions = new(httpOptions)
    {
        Enabled = broadcastingOptions.Enabled,
    };

    /// <inheritdoc />
    /// <example><code>endpoints.Map(app);</code></example>
    public override void Map(IEndpointRouteBuilder app)
    {
        if (!this.endpointOptions.Enabled)
        {
            return;
        }

        if (httpOptions.HasInvalidReceiverSettings(app.ServiceProvider))
        {
            logger?.LogError("[{LogKey}] Invalid authentication settings for {Receiver}. HTTP broadcasts will be rejected.",
                "UTL", HttpBroadcastTransport.ClientName);
        }

        var group = this.MapGroup(app, this.endpointOptions);
        var bodyLimit = httpOptions.GetRequestBodyLimit(broadcastingOptions.MaximumPayloadBytes);
        group
            .MapPost(string.Empty, (Func<HttpContext, Task<IResult>>)this.ReceiveAsync)
            .WithName("_bdk.Broadcasting.Receive")
            .WithMetadata(new RequestSizeLimitAttribute(bodyLimit))
            .DisableAntiforgery();
    }

    private async ValueTask<bool> AuthorizeAsync(HttpContext context)
    {
        try
        {
            if (httpOptions.HasPolicyConflict || (!context.Request.IsHttps && (httpOptions.RequireHttps || httpOptions.ClientCertificateValidator != null)))
            {
                return false;
            }

            if (httpOptions.ClientCertificateValidator != null)
            {
                var certificate = await context.Connection.GetClientCertificateAsync(context.RequestAborted).ConfigureAwait(false);
                if (certificate == null || !httpOptions.ClientCertificateValidator(certificate))
                {
                    return false;
                }
            }

            var policy = context.RequestServices.GetService<IBroadcastHttpReceiverPolicy>();
            if (httpOptions.ReceiverPolicyType != null && !httpOptions.ReceiverPolicyType.IsInstanceOfType(policy))
            {
                return false;
            }

            return policy == null
                ? !httpOptions.RequireAuthentication || httpOptions.ClientCertificateValidator != null
                : (await policy.AuthorizeAsync(context, context.RequestAborted).ConfigureAwait(false)).IsSuccess;
        }
        catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
        {
            // Policy and provider failures cannot fall through to anonymous delivery.
            return false;
        }
    }

    private async Task<IResult> ReceiveAsync(HttpContext context)
    {
        if (!await this.AuthorizeAsync(context).ConfigureAwait(false))
        {
            metrics?.Increment("bdk_broadcasting_authentication", "rejected");
            if (logger is not null)
            {
                BroadcastingTypedLogger.LogAuthenticationRejected(logger, "UTL");
            }

            return Results.Json(
                new BroadcastNodeDeliveryResult(
                    broadcastingOptions.NodeIdentity ?? string.Empty,
                    BroadcastDeliveryOutcome.Rejected,
                    "Broadcast transport authentication failed."
                ),
                statusCode: (int)HttpStatusCode.Unauthorized
            );
        }

        metrics?.Increment("bdk_broadcasting_authentication", "accepted");
        var bodyLimit = httpOptions.GetRequestBodyLimit(broadcastingOptions.MaximumPayloadBytes);
        var bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
        {
            bodySizeFeature.MaxRequestBodySize = bodyLimit;
        }

        if (context.Request.ContentLength is > 0 && context.Request.ContentLength > bodyLimit)
        {
            return Results.Json(
                new BroadcastNodeDeliveryResult(
                    broadcastingOptions.NodeIdentity ?? string.Empty,
                    BroadcastDeliveryOutcome.Rejected,
                    "Request body exceeds the configured limit."
                ),
                statusCode: (int)HttpStatusCode.RequestEntityTooLarge
            );
        }

        BroadcastEnvelope envelope;
        try
        {
            envelope = await context
                .Request.ReadFromJsonAsync<BroadcastEnvelope>(context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (BadHttpRequestException exception)
            when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.Json(
                new BroadcastNodeDeliveryResult(
                    broadcastingOptions.NodeIdentity ?? string.Empty,
                    BroadcastDeliveryOutcome.Rejected,
                    "Request body exceeds the configured limit."
                ),
                statusCode: StatusCodes.Status413PayloadTooLarge
            );
        }
        catch
        {
            return Results.Json(
                new BroadcastNodeDeliveryResult(
                    broadcastingOptions.NodeIdentity ?? string.Empty,
                    BroadcastDeliveryOutcome.Rejected,
                    "Malformed broadcast envelope."
                ),
                statusCode: (int)HttpStatusCode.BadRequest
            );
        }

        if (envelope is null)
        {
            return Results.BadRequest();
        }

        var result = await receiver
            .ReceiveAsync(envelope, context.RequestAborted)
            .ConfigureAwait(false);
        var statusCode = result.Outcome switch
        {
            BroadcastDeliveryOutcome.Accepted
            or BroadcastDeliveryOutcome.AlreadyProcessed
            or BroadcastDeliveryOutcome.Expired
            or BroadcastDeliveryOutcome.Unsupported => HttpStatusCode.OK,
            BroadcastDeliveryOutcome.Rejected
                when string.Equals(
                    result.Detail,
                    "Target scope is not configured locally.",
                    StringComparison.Ordinal
                ) => HttpStatusCode.Forbidden,
            BroadcastDeliveryOutcome.Rejected => HttpStatusCode.BadRequest,
            _ => HttpStatusCode.InternalServerError,
        };
        return Results.Json(result, statusCode: (int)statusCode);
    }
}
