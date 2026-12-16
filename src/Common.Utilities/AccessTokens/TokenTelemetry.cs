// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Logging;

/// <summary>Reports caller outcomes separately from work shared by several callers.</summary>
/// <example><code>services.AddAccessTokens(tokens =&gt; tokens.WithMetrics());</code></example>
public sealed class TokenTelemetry(ILogger<AccessTokenProvider> logger, IMetricsService metrics)
{
    internal void Configuration(AccessTokenRegistration registration)
    {
        if (registration.Invalid != null)
        {
            logger?.LogError("[AccessTokens] Configuration error for {TokenName} ({Reason})", registration.Name, registration.Invalid);
        }
        else if (registration.Bypass)
        {
            logger?.LogWarning("[AccessTokens] Server certificate validation disabled for {TokenName}", registration.Name);
        }
    }

    internal void Wait(string name, string decision) =>
        logger?.LogDebug("[AccessTokens] Awaiting token for {TokenName} ({Decision})", name, decision);

    internal void Request(string name, string outcome)
    {
        if (outcome is "hit" or "cancelled" or "blocked")
        {
            logger?.LogDebug("[AccessTokens] Request for {TokenName} ({Outcome})", name, outcome);
        }

        this.Measure("requests", outcome);
    }

    internal void Invalidate(string name, string trigger)
    {
        logger?.LogInformation("[AccessTokens] Invalidated {TokenName} ({Trigger})", name, trigger);
        this.Measure("invalidations", trigger);
    }

    internal void Rejection(string name, bool simulated)
    {
        var reason = simulated ? "simulated" : "remote";
        logger?.LogWarning("[AccessTokens] Token rejected for {TokenName} ({Reason})", name, reason);
        this.Measure("rejections", reason);
    }

    internal void Replay() => this.Measure("retries", "replay");

    internal void BeginAttempt(AccessTokenRegistration registration, AccessTokenAttempt attempt, bool retry)
    {
        logger?.LogInformation(
            "[AccessTokens] Started {Operation} of {TokenName} using {Source} ({AttemptId}, {Trigger}, {CorrelationId})",
            attempt.Operation, registration.Name, registration.Source, attempt.AttemptId, attempt.Trigger, CorrelationId.Current);
        if (retry)
        {
            this.Measure("retries", "renewal");
        }
    }

    internal void CompleteAttempt(AccessTokenRegistration registration, AccessTokenAttempt attempt, DateTimeOffset? expiresAt, DateTimeOffset? renewAt, DateTimeOffset? retryAt, bool recovery)
    {
        var level = attempt.Outcome switch
        {
            "failed" => LogLevel.Error,
            "fallback" => LogLevel.Warning,
            _ => LogLevel.Information
        };
        logger?.Log(level,
            "[AccessTokens] Completed {Operation} of {TokenName} using {Source} ({AttemptId}, {Trigger}, {CorrelationId}) " +
            "with {Outcome} in {ElapsedMs} ms ({Reason}, expires {ExpiresAt}, renew {RenewAt}, retry {RetryAt})",
            attempt.Operation, registration.Name, registration.Source, attempt.AttemptId, attempt.Trigger, CorrelationId.Current,
            attempt.Outcome, attempt.Duration.TotalMilliseconds, attempt.Failure, expiresAt, renewAt, retryAt);

        if (retryAt.HasValue)
        {
            logger?.LogWarning("[AccessTokens] Delaying retry for {TokenName} until {RetryAt} ({Reason})", registration.Name, retryAt, attempt.Failure);
        }

        if (recovery)
        {
            logger?.LogInformation("[AccessTokens] Recovered {TokenName} ({AttemptId})", registration.Name, attempt.AttemptId);
            this.Measure("recoveries", "success");
        }

        this.Measure("acquisitions", attempt.Outcome, attempt, registration.Source);
    }

    private void Measure(string instrument, string outcome, AccessTokenAttempt attempt = null, string source = null)
    {
        if (metrics == null)
        {
            return;
        }

        try
        {
            ReadOnlySpan<MetricTag> tags = attempt == null
                ? [new(instrument == "retries" ? "operation" : "outcome", outcome)]
                : [new("outcome", outcome), new("operation", attempt.Operation), new("trigger", attempt.Trigger),
                   new("source", source), new("reason", attempt.Failure ?? "none")];
            metrics.AddCounter(Metrics.NormalizeName("access_tokens_" + instrument), 1, tags);
            if (attempt != null)
            {
                metrics.RecordHistogram(Metrics.NormalizeName("access_tokens_acquisition_duration"), attempt.Duration.TotalMilliseconds, "ms", tags);
            }
        }
        catch (Exception)
        {
            // An optional measurement sink cannot change publication or strand callers.
        }
    }
}
