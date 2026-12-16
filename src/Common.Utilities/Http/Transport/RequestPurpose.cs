// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies the caller within the local request pipeline. No marker is sent on the wire.</summary>
/// <example><code>request.ForIntegration(RequestPurpose.Discovery);</code></example>
public enum RequestPurpose
{
    Application,
    Health,
    Discovery,
    Token,
    Secret,
    Broadcasting
}

/// <summary>Associates operation context with a single outgoing request.</summary>
/// <example><code>request.WithIdempotencyKey(shipmentId.ToString());</code></example>
public static class DevKitHttpRequestExtensions
{
    internal const string BroadcastClient = "BridgingIT.DevKit.Broadcasting";
    internal static readonly HttpRequestOptionsKey<bool> Dispatched = new("bdk.dispatched");
    internal static readonly HttpRequestOptionsKey<RequestPurpose> Purpose = new("bdk.purpose");
    internal static readonly HttpRequestOptionsKey<Uri> Peer = new("bdk.approved-peer");
    internal static readonly HttpRequestOptionsKey<string> Key = new("bdk.idempotency");
    internal static readonly HttpRequestOptionsKey<bool> Replay = new("bdk.write-retry");

    /// <summary>Checks whether an operation reached real transport, even if sending was later cancelled.</summary>
    /// <example><code>var contacted = request.WasDispatched();</code></example>
    public static bool WasDispatched(this HttpRequestMessage request) =>
        request.Options.TryGetValue(Dispatched, out var sent) && sent;

    /// <summary>Marks an independently approved peer for the named Broadcasting transport only.</summary>
    /// <example><code>request.ForBroadcasting(destinationApproved: true);</code></example>
    public static HttpRequestMessage ForBroadcasting(this HttpRequestMessage request, bool destinationApproved = false)
    {
        request.Options.Set(Purpose, RequestPurpose.Broadcasting);
        request.Options.Set(Peer, destinationApproved ? request.RequestUri : null);
        return request;
    }

    /// <summary>Excludes supporting service traffic from application simulations.</summary>
    /// <example><code>request.ForIntegration(RequestPurpose.Secret);</code></example>
    public static HttpRequestMessage ForIntegration(this HttpRequestMessage request, RequestPurpose purpose)
    {
        if (purpose is not (RequestPurpose.Discovery or RequestPurpose.Token or RequestPurpose.Secret))
        {
            throw new ArgumentOutOfRangeException(nameof(purpose));
        }

        request.Options.Set(Purpose, purpose);
        return request;
    }

    /// <summary>Supplies a stable partner key across invocations of the same logical write.</summary>
    /// <example><code>request.WithIdempotencyKey(shipmentId.ToString());</code></example>
    public static HttpRequestMessage WithIdempotencyKey(this HttpRequestMessage request, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        request.Options.Set(Key, key);
        return request;
    }

    /// <summary>Opts this deduplicated write into replay, or opts it out of the client default.</summary>
    /// <example><code>request.WithWriteRetries();</code></example>
    public static HttpRequestMessage WithWriteRetries(this HttpRequestMessage request, bool enabled = true)
    {
        request.Options.Set(Replay, enabled);
        return request;
    }
}

/// <summary>Indicates that local policy or credential resolution stopped dispatch.</summary>
/// <example><code>catch (OutboundRequestException error) { Record(error.Code); }</code></example>
public sealed class OutboundRequestException : HttpRequestException
{
    internal OutboundRequestException(string code) : base($"Outbound HTTP operation blocked ({code}).") => this.Code = code;

    /// <summary>Gets a safe category without request, credential or provider data.</summary>
    /// <example><code>var blocked = error.Code == "SecretsNotReady";</code></example>
    public string Code { get; }
}
