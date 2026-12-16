// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Collections.Frozen;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

/// <summary>Exposes active requests separately from passive observations of configured external endpoints.</summary>
/// <example><code>var result = await checks.TestAsync("shipping", cancellationToken);</code></example>
public interface IExternalApiCheck
{
    /// <summary>Gets the most recent endpoint observation and local dependency block without making a request.</summary>
    /// <example><code>var status = checks.GetStatus("shipping");</code></example>
    Result<ExternalApiStatus> GetStatus(string name);

    /// <summary>Tests the configured endpoint using its client policy and one deadline. Callers cannot override the destination.</summary>
    /// <example><code>var observation = await checks.TestAsync("shipping", cancellationToken);</code></example>
    Task<Result<ExternalApiStatus>> TestAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Describes the endpoint observation separately from local credential failures and its contribution to readiness.</summary>
/// <example><code>var time = checks.GetStatus("shipping").Value.TestedAt;</code></example>
public sealed record ExternalApiStatus(
    string Name,
    string State,
    bool Enabled,
    bool Scheduled,
    string Readiness,
    DateTimeOffset? TestedAt = null,
    int? StatusCode = null,
    TimeSpan? Duration = null,
    string BlockedReason = null,
    bool IsStale = false,
    bool AllowAnonymous = false,
    HealthStatus? ReadinessContribution = null,
    string FailureReason = null);

/// <summary>Runs configured external checks through the client's isolated health transport and records bounded, payload-free observations.</summary>
/// <example><code>var checks = services.GetRequiredService&lt;IExternalApiCheck&gt;();</code></example>
public sealed class ExternalApiCheck : IExternalApiCheck
{
    private readonly IHttpClientHealthTransport transport;
    private readonly TimeProvider time;
    private readonly IMetricsService metrics;
    private readonly FrozenDictionary<string, Endpoint> endpoints;

    /// <summary>Freezes the named check policies without resolving credentials or contacting a partner.</summary>
    /// <example><code>var checks = new ExternalApiCheck(transport, clock, clients);</code></example>
    public ExternalApiCheck(IHttpClientHealthTransport transport, TimeProvider time, IHttpClientStatusProvider clients,
        ILogger<ExternalApiCheck> logger = null, IMetricsService metrics = null)
    {
        this.transport = transport;
        this.time = time;
        this.metrics = metrics;
        this.endpoints = transport.Names.ToFrozenDictionary(name => name, name =>
        {
            var client = clients.GetStatus(name);
            var result = transport.GetOptions(name);
            var options = result.IsSuccess ? result.Value : null;
            var state = result.IsFailure || client.IsFailure ? "Invalid configuration" :
                string.IsNullOrWhiteSpace(options?.Endpoint) ? "Not configured" :
                !options.Enabled ? "Disabled" :
                !IsValid(options) || (options.AllowAnonymous && client.Value.RequiresAuthentication) || client.Value.ConfigurationError
                    ? "Invalid configuration" : "Not tested";
            if (state == "Invalid configuration" && client.IsSuccess && !client.Value.ConfigurationError)
            {
                logger?.LogError("[{LogKey}] invalid external check configuration (client={Client})", "HttpClients", name);
            }

            var enabled = state == "Not tested";
            return new Endpoint(options, client.IsSuccess && client.Value.MetricsEnabled, new ExternalApiStatus(
                name, state, enabled, enabled && options.Interval.HasValue, options?.Readiness ?? "DiagnosticsOnly",
                AllowAnonymous: options?.AllowAnonymous == true));
        }, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    /// <example><code>var result = checks.GetStatus("shipping");</code></example>
    public Result<ExternalApiStatus> GetStatus(string name)
    {
        if (name == null || !this.endpoints.TryGetValue(name, out var endpoint))
        {
            return Failure("NotConfigured");
        }

        var status = Volatile.Read(ref endpoint.Status);
        if (!status.Scheduled)
        {
            return Result<ExternalApiStatus>.Success(status);
        }

        var stale = status.TestedAt.HasValue && this.time.GetUtcNow() - status.TestedAt.Value >=
            (endpoint.Options.Freshness ?? endpoint.Options.Interval.Value * 2);
        HealthStatus? contribution = status.Readiness.ToUpperInvariant() switch
        {
            "DIAGNOSTICSONLY" => null,
            "REQUIRED" when status.State == "Unhealthy" => HealthStatus.Unhealthy,
            _ when stale || status.State != "Healthy" => HealthStatus.Degraded,
            _ => HealthStatus.Healthy
        };
        return Result<ExternalApiStatus>.Success(status with { IsStale = stale, ReadinessContribution = contribution });
    }

    /// <inheritdoc />
    /// <example><code>var result = await checks.TestAsync("shipping", cancellationToken);</code></example>
    public async Task<Result<ExternalApiStatus>> TestAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (name == null || !this.endpoints.TryGetValue(name, out var endpoint))
        {
            return Failure("NotConfigured");
        }

        var status = Volatile.Read(ref endpoint.Status);
        if (!status.Enabled)
        {
            return Failure(status.State switch
            {
                "Not configured" => "NotConfigured",
                "Disabled" => "Disabled",
                _ => "ConfigurationError"
            });
        }

        var options = endpoint.Options;
        var start = this.time.GetTimestamp();
        using var deadline = new CancellationDeadline(options.Timeout, this.time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        var accepted = false;
        int? code = null;
        string blocked = null;
        string failure = null;
        try
        {
            var attempt = this.transport.SendAsync(name, linked.Token);
            Result<HttpResponseMessage> response;
            try
            {
                response = await attempt.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _ = DisposeLateAsync(attempt);
                throw;
            }

            if (response.IsFailure)
            {
                var reason = response.Errors.OfType<IntegrationError>().FirstOrDefault()?.Code;
                if (reason is "SecretsNotReady" or "SecretUnavailable" or "CircularDependency" or "DestinationDenied" or "ConfigurationError")
                {
                    blocked = reason;
                }
                else
                {
                    failure = reason switch
                    {
                        "Timeout" or "NetworkError" or "RemoteRejection" => reason,
                        _ => "CredentialFailure"
                    };
                }
            }
            else
            {
                using var message = response.Value;
                code = (int)message.StatusCode;
                accepted = options.ExpectedStatusCodes is { Length: > 0 } expected
                    ? expected.Contains(code.Value) : message.IsSuccessStatusCode;
                if (!accepted)
                {
                    failure = code is 401 or 403 ? "RemoteRejection" : "UnexpectedStatus";
                }

                if (accepted && options.Validator != null)
                {
                    failure = "ValidationFailed";
                    var validation = await options.Validator(message, linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
                    accepted = validation.IsSuccess;
                }
            }
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            accepted = false;
            failure ??= IntegrationError.FromException(exception, "HttpClients", "Test", cancellationToken).Code;
            if (exception is OutboundRequestException { Code: "SecretsNotReady" or "SecretUnavailable" } local)
            {
                blocked = local.Code;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (blocked != null)
        {
            lock (endpoint)
            {
                Volatile.Write(ref endpoint.Status, endpoint.Status with { BlockedReason = blocked });
            }

            this.Record(endpoint, "Blocked");
            return Failure(blocked);
        }

        var elapsed = this.time.GetElapsedTime(start);
        if (deadline.IsCancellationRequested)
        {
            accepted = false;
            failure = "Timeout";
        }

        var state = !accepted ? "Unhealthy" :
            elapsed > options.LatencyWarning ? "Degraded" : "Healthy";
        lock (endpoint)
        {
            Volatile.Write(ref endpoint.Status, new ExternalApiStatus(name, state, true, status.Scheduled,
                status.Readiness, this.time.GetUtcNow(), code, elapsed, AllowAnonymous: options.AllowAnonymous,
                FailureReason: accepted ? null : failure));
        }

        this.Record(endpoint, state);
        return this.GetStatus(name);
    }

    private static bool IsValid(HttpClientHealthOptions options) =>
        options.Timeout > TimeSpan.Zero && options.Timeout <= TimeSpan.FromDays(1) &&
        options.Interval is not { Ticks: <= 0 } && options.Interval.GetValueOrDefault() <= TimeSpan.FromDays(365) &&
        options.Freshness is not { Ticks: <= 0 } && options.LatencyWarning is not { Ticks: < 0 } &&
        options.ExpectedStatusCodes?.Any(code => code is < 100 or > 599) != true &&
        options.Readiness?.ToUpperInvariant() is "DIAGNOSTICSONLY" or "OPTIONAL" or "REQUIRED";

    private static Result<ExternalApiStatus> Failure(string code) =>
        Result<ExternalApiStatus>.Failure(new IntegrationError(code, "External check could not run.", "HttpClients", "Test"));

    private static async Task DisposeLateAsync(Task<Result<HttpResponseMessage>> pending)
    {
        try
        {
            var response = await pending.ConfigureAwait(false);
            if (response.IsSuccess)
            {
                response.Value?.Dispose();
            }
        }
        catch (Exception)
        {
            // The caller already observed cancellation or timeout. Never retain a late transport exception.
        }
    }

    private void Record(Endpoint endpoint, string outcome)
    {
        if (!endpoint.MetricsEnabled)
        {
            return;
        }

        try
        {
            this.metrics?.AddCounter("bdk_httpclients_checks", 1, [new("outcome", outcome)]);
        }
        catch (Exception)
        {
            // Optional instrumentation must not change a partner observation.
        }
    }

    private sealed class Endpoint(HttpClientHealthOptions options, bool metricsEnabled, ExternalApiStatus initial)
    {
        public readonly HttpClientHealthOptions Options = options;
        public readonly bool MetricsEnabled = metricsEnabled;
        public ExternalApiStatus Status = initial;
    }
}
