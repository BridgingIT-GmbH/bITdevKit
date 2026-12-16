// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web;

using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

/// <summary>Authorizes inbound broadcasts independently of the application's default or fallback authorization policy.</summary>
/// <example><code>services.AddBroadcasting().WithHttpTransport().WithHttpReceiverPolicy&lt;OrdersReceiverPolicy&gt;();</code></example>
public interface IBroadcastHttpReceiverPolicy
{
    /// <summary>Checks the peer's identity and permission to broadcast without reading the request body.</summary>
    /// <example><code>var result = await policy.AuthorizeAsync(context, context.RequestAborted);</code></example>
    ValueTask<Result> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken = default);
}

/// <summary>Checks each advertised destination against a trusted source independent of the registry.</summary>
/// <example><code>services.AddSingleton&lt;IBroadcastPeerTrustPolicy, OrdersPeerDirectory&gt;();</code></example>
public interface IBroadcastPeerTrustPolicy
{
    /// <summary>Approves one peer and absolute receiver URI for this send only. Failure denies delivery.</summary>
    /// <example><code>var result = await policy.ApproveAsync(peer, destination, cancellationToken);</code></example>
    ValueTask<Result> ApproveAsync(
        BroadcastNodeRegistration peer,
        Uri destination,
        CancellationToken cancellationToken = default);
}

/// <summary>Checks the exact UTF-8 bytes of the node's current shared secret.</summary>
/// <example><code>services.AddBroadcasting().WithHttpTransport(o => o.SharedSecretFromConfiguration(configuration));</code></example>
public sealed class SharedSecretBroadcastHttpReceiverPolicy(BroadcastingHttpOptions options) : IBroadcastHttpReceiverPolicy
{
    /// <summary>Gets the Base64-encoded Broadcasting shared-secret header name.</summary>
    /// <example><code>var name = SharedSecretBroadcastHttpReceiverPolicy.HeaderName;</code></example>
    public const string HeaderName = "X-Bdk-Broadcast-Key";

    /// <inheritdoc />
    /// <example><code>var result = await policy.AuthorizeAsync(context);</code></example>
    public async ValueTask<Result> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var values = context.Request.Headers[HeaderName];
        var encoded = values.Count == 0 ? string.Empty : values[0] ?? string.Empty;
        if (values.Count > 1)
        {
            return Result.Failure();
        }

        var supplied = new byte[encoded.Length / 4 * 3];
        if (!Convert.TryFromBase64String(encoded, supplied, out var length)
            || Convert.ToBase64String(supplied, 0, length) != encoded)
        {
            return Result.Failure();
        }

        var secret = await options.ReadSharedSecretAsync(context.RequestServices, options.RequireAuthentication, cancellationToken).ConfigureAwait(false);
        return secret != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), supplied.AsSpan(0, length))
            ? Result.Success()
            : Result.Failure();
    }
}

/// <summary>Authenticates only through the specified bearer scheme and checks application and audience on the same identity.</summary>
/// <example><code>services.AddBroadcasting().WithHttpTransport(o => o.RequireBearerToken("orders-broadcast", "orders-service"));</code></example>
public sealed class BearerBroadcastHttpReceiverPolicy(BroadcastingHttpOptions options) : IBroadcastHttpReceiverPolicy
{
    /// <inheritdoc />
    /// <example><code>var result = await policy.AuthorizeAsync(context);</code></example>
    public async ValueTask<Result> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var values = context.Request.Headers.Authorization;
        if (values.Count != 1
            || !AuthenticationHeaderValue.TryParse(values[0], out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter)
            || options.HasInvalidReceiverSettings(context.RequestServices))
        {
            return Result.Failure();
        }

        var ticket = await context.AuthenticateAsync(options.BearerScheme).ConfigureAwait(false);
        if (!ticket.Succeeded)
        {
            return Result.Failure();
        }

        foreach (var identity in ticket.Principal.Identities.Where(i => i.IsAuthenticated && i.HasClaim("aud", options.Audience)))
        {
            var applications = identity.Claims.Where(c => c.Type is "client_id" or "azp" or "appid").ToArray();
            if (applications.Length > 0 && applications.All(c => c.Value == options.ApplicationId))
            {
                return Result.Success();
            }
        }

        return Result.Failure();
    }
}
