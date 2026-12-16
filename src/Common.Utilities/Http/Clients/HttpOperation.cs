// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>Tracks the independent replay budgets and final measurement for a single request.</summary>
/// <example><code>var operations = clients.GetStatus("shipping").Value.History;</code></example>
public sealed class HttpOperation
{
    internal readonly HttpClientProfile client;
    internal readonly Uri address;
    internal readonly TimeSpan timeout;
    internal readonly HttpCredentialResolver credentials;
    internal readonly RequestPurpose purpose;
    internal readonly bool record;
    internal readonly string method;
    internal readonly long start;
    internal readonly string correlationId;
    internal readonly List<string> simulations = [];
    internal bool canRetry;
    internal bool canAuthenticate;
    internal int attempts;
    internal int retries;
    internal int replays;
    internal int partnerFailures;
    internal int timeouts;
    internal int networkErrors;
    internal int throttled;
    internal TimeSpan delay;
    internal TimeSpan delays;
    internal string simulation;
    internal bool sent;
    internal CancellationToken deadline;
    internal bool lastTimedOut;

    internal HttpOperation(HttpClientProfile client, HttpRequestMessage request, IServiceProvider services)
    {
        this.client = client;
        (this.address, this.timeout) = HttpClientPipeline.GetSettings(client, request);
        this.start = client.time.GetTimestamp();
        this.correlationId = CorrelationId.IsValid(CorrelationId.Current) ? CorrelationId.Current : CorrelationIdGenerator.Create();
        this.method = request.Method.Method switch
        {
            "GET" or "HEAD" or "POST" or "PUT" or "DELETE" or "PATCH" or "OPTIONS" or "TRACE" => request.Method.Method,
            _ => "OTHER"
        };
        request.Options.TryGetValue(DevKitHttpRequestExtensions.Purpose, out var selected);
        this.purpose = HttpClientHealthTransport.IsHealthRequest(request) ? RequestPurpose.Health :
            client.broadcast ? RequestPurpose.Broadcasting :
            selected is RequestPurpose.Discovery or RequestPurpose.Token or RequestPurpose.Secret ? selected : RequestPurpose.Application;
        this.record = this.purpose is RequestPurpose.Application or RequestPurpose.Broadcasting;
        this.credentials = new HttpCredentialResolver(services, client, this.purpose == RequestPurpose.Health && client.health.AllowAnonymous);
    }

    internal bool TimedOut() => this.deadline.IsCancellationRequested ||
        this.timeout != Timeout.InfiniteTimeSpan && this.client.time.GetElapsedTime(this.start) >= this.timeout;

    internal void SetReplayPolicy(HttpRequestMessage request)
    {
        var read = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
        var write = request.Method == HttpMethod.Post || request.Method == HttpMethod.Put ||
            request.Method == HttpMethod.Patch || request.Method == HttpMethod.Delete;
        var propagate = write && this.client.idempotency && this.purpose == RequestPurpose.Application;
        if (propagate)
        {
            if (request.Headers.TryGetValues(this.client.keyHeader, out var existing))
            {
                if (existing.Take(2).Count() != 1 || string.IsNullOrWhiteSpace(existing.First()))
                {
                    throw new OutboundRequestException("ConfigurationError");
                }
            }
            else
            {
                var key = request.Options.TryGetValue(DevKitHttpRequestExtensions.Key, out var supplied) ? supplied : Guid.NewGuid().ToString();
                request.Headers.Add(this.client.keyHeader, key);
            }
        }

        var replayable = request.Content is null or ByteArrayContent ||
            request.Content is System.Net.Http.Json.JsonContent json && json.Value is not Stream &&
            json.Value?.GetType().GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>)) != true;
        var optIn = request.Options.TryGetValue(DevKitHttpRequestExtensions.Replay, out var enabled) ? enabled : this.client.writeRetries;
        this.canRetry = replayable && (read || (propagate && optIn));
        this.canAuthenticate = replayable && this.purpose is RequestPurpose.Health or RequestPurpose.Application &&
            (this.client.replay ?? ((read && request.Content == null) || (propagate && optIn)));
    }
}
