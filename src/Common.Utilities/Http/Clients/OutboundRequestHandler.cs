// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

/// <summary>Applies one deadline, authorization snapshot, retry budget and final observation per operation.</summary>
/// <example><code>var response = await client.GetAsync("orders", cancellationToken);</code></example>
public sealed class OutboundRequestHandler : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<HttpOperation> Operation = new("bdk.http-operation");
    private readonly HttpClientProfile client;
    private readonly IServiceScopeFactory scopes;
    private readonly HttpMessageInvoker host;
    private readonly HttpResilience resilience;
    private readonly CertificateTransport tls;

    internal OutboundRequestHandler(HttpClientProfile client, IServiceScopeFactory scopes, ResilienceHandler[] existing, bool managesTls)
    {
        this.client = client;
        this.scopes = scopes;
        this.tls = managesTls ? new CertificateTransport() : null;
        if (existing.Length > 0)
        {
            HttpMessageHandler inner = new HostAttemptHandler(this);
            foreach (var handler in existing.Reverse())
            {
                handler.InnerHandler = inner;
                inner = handler;
            }

            this.host = new HttpMessageInvoker(inner);
        }
        else if (client.resilience.enabled && !client.invalid)
        {
            this.resilience = client.GetPipeline();
        }
    }

    internal static NotSupportedException SynchronousSendNotSupported() => new("DevKit HTTP clients require SendAsync.");

    /// <summary>Also reject direct synchronous use of the pooled handler through IHttpMessageHandlerFactory.</summary>
    /// <example><code>await client.SendAsync(request, cancellationToken);</code></example>
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw SynchronousSendNotSupported();

    /// <inheritdoc />
    /// <example><code>await client.SendAsync(request, cancellationToken);</code></example>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await using var scope = this.scopes.CreateAsyncScope();
        var operation = new HttpOperation(this.client, request, scope.ServiceProvider);
        using var correlation = CorrelationId.BeginScope(operation.correlationId);
        using var credentials = operation.credentials;
        var outcome = "CredentialFailure";
        int? status = null;
        try
        {
            if (this.client.invalid) { throw new OutboundRequestException("ConfigurationError"); }

            if (!this.client.Approve(request, operation.address)) { throw new OutboundRequestException("DestinationDenied"); }

            using var frame = LookupChain.Enter("HttpClients", this.client.name);
            if (frame == null) { throw new OutboundRequestException("CircularDependency"); }

            var budget = operation.purpose == RequestPurpose.Health ? this.client.health.Timeout : operation.timeout;
            using var deadline = budget == Timeout.InfiniteTimeSpan ? null : new CancellationDeadline(budget, this.client.time);
            operation.deadline = deadline?.Token ?? default;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(operation.deadline, cancellationToken);
            var token = source.Token;
            token.ThrowIfCancellationRequested();
            operation.SetReplayPolicy(request);
            await credentials.ResolveAsync(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var response = await this.DispatchAsync(request, operation, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                response.Dispose();
                token.ThrowIfCancellationRequested();
            }

            status = (int)response.StatusCode;
            outcome = response.IsSuccessStatusCode ? "Success" : "HttpError";
            return response;
        }
        catch (OutboundRequestException error)
        {
            outcome = error.Code;
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !operation.TimedOut())
        {
            outcome = "Cancelled";
            throw;
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
        {
            outcome = "Timeout";
            throw new TaskCanceledException("HTTP operation timed out.", new TimeoutException(), cancellationToken);
        }
        catch (Exception error)
        {
            if (operation.attempts == 0) { throw new OutboundRequestException("CredentialFailure"); }

            outcome = error is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                ? "TlsFailure" : "NetworkError";
            throw new HttpRequestException("HTTP transport failed.");
        }
        finally
        {
            this.client.recorder.CompleteRequest(operation, status, outcome);
        }
    }

    /// <inheritdoc />
    /// <example><code>handler.Dispose();</code></example>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            this.host?.Dispose();
            this.tls?.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task<HttpResponseMessage> DispatchAsync(HttpRequestMessage request, HttpOperation operation, CancellationToken token)
    {
        if (operation.purpose == RequestPurpose.Application)
        {
            if (this.host != null && operation.canRetry)
            {
                request.Options.Set(Operation, operation);
                try
                {
                    return await this.host.SendAsync(request, token).ConfigureAwait(false);
                }
                catch (PolicyFailure blocked)
                {
                    throw new OutboundRequestException(blocked.Code);
                }
                finally
                {
                    ((IDictionary<string, object>)request.Options).Remove(Operation.Key);
                }
            }

            if (this.resilience != null)
            {
                return await this.resilience.ExecuteAsync(operation, ct => this.SendWithChallengeAsync(request, operation, ct), token)
                    .ConfigureAwait(false);
            }
        }

        return await this.SendWithChallengeAsync(request, operation, token).ConfigureAwait(false);
    }

    // Keep both deliveries in the same retry execution, including when the application supplies the policy.
    private async Task<HttpResponseMessage> SendWithChallengeAsync(HttpRequestMessage request, HttpOperation operation, CancellationToken token)
    {
        while (true)
        {
            var response = await this.AttemptAsync(request, operation, token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!await BearerChallengeHandler.HandleChallengeAsync(operation, response, token).ConfigureAwait(false))
                {
                    return response;
                }
            }
            catch
            {
                response.Dispose();
                throw;
            }

            response.Dispose();
        }
    }

    private async Task<HttpResponseMessage> AttemptAsync(HttpRequestMessage request, HttpOperation operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!this.client.Approve(request, operation.address)) { throw new OutboundRequestException("DestinationDenied"); }

        try
        {
            await operation.credentials.PrepareAsync(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            operation.credentials.Clear(request);
            if (error is OutboundRequestException or OperationCanceledException) { throw; }

            throw new OutboundRequestException("CredentialFailure");
        }

        using var deadline = this.resilience != null && operation.purpose == RequestPurpose.Application
            ? new CancellationDeadline(this.client.resilience.attempt, this.client.time) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline?.Token ?? default);
        var started = this.client.time.GetTimestamp();
        operation.simulation = null;
        operation.sent = false;
        operation.attempts++;
        int? status = null;
        var outcome = "NetworkError";
        try
        {
            var response = await this.client.chaos.SendAsync(request, operation, linked.Token).ConfigureAwait(false);
            if (response == null)
            {
                linked.Token.ThrowIfCancellationRequested();
                await operation.credentials.VerifyBindingAsync(request, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                operation.credentials.ApplyQuery(request);
                operation.sent = true;
                request.Options.Set(DevKitHttpRequestExtensions.Dispatched, true);
                response = this.tls == null ? await base.SendAsync(request, linked.Token).ConfigureAwait(false)
                    : await this.tls.SendAsync(operation, request, linked.Token).ConfigureAwait(false);
            }

            if (linked.IsCancellationRequested)
            {
                response.Dispose();
                linked.Token.ThrowIfCancellationRequested();
            }

            status = (int)response.StatusCode;
            outcome = response.IsSuccessStatusCode ? "Success" : "HttpError";
            return response;
        }
        catch (OutboundRequestException error)
        {
            outcome = error.Code;
            throw;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcome = operation.TimedOut() ? "Timeout" : "Cancelled";
            throw;
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            outcome = "Timeout";
            throw new TimeoutException("HTTP attempt timed out.");
        }
        finally
        {
            operation.credentials.Clear(request);
            this.client.recorder.RecordAttempt(operation, status, outcome, this.client.time.GetElapsedTime(started));
        }
    }

    // A standard host HTTP retry handler treats all HttpRequestExceptions as transient, even local denials.
    private sealed class PolicyFailure(string code) : Exception
    {
        /// <summary>Gets the local reason for stopping this attempt.</summary>
        /// <example><code>var reason = failure.Code;</code></example>
        public string Code { get; } = code;
    }

    private sealed class HostAttemptHandler(OutboundRequestHandler owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.Options.TryGetValue(Operation, out var operation)) { throw new OutboundRequestException("ConfigurationError"); }

            if (operation.attempts > operation.replays) { operation.retries++; }

            try
            {
                return await owner.SendWithChallengeAsync(request, operation, cancellationToken).ConfigureAwait(false);
            }
            catch (OutboundRequestException blocked)
            {
                throw new PolicyFailure(blocked.Code);
            }
        }
    }
}
