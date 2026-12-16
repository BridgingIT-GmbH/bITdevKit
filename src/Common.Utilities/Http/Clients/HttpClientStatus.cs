// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>Exposes passive client statistics independently of a dashboard or metric listener.</summary>
/// <example><code>var clients = provider.GetStatus().Value;</code></example>
public interface IHttpClientStatusProvider
{
    /// <summary>Reads all participating clients in name order.</summary>
    /// <example><code>var clients = provider.GetStatus();</code></example>
    Result<IReadOnlyList<HttpClientStatus>> GetStatus();

    /// <summary>Reads one client's current configuration summary and retained outcomes.</summary>
    /// <example><code>var traffic = provider.GetStatus("shipping").Value.Traffic;</code></example>
    Result<HttpClientStatus> GetStatus(string name);
}

/// <summary>Summarizes effective policy, dependency names and bounded traffic without credential material.</summary>
/// <example><code>var warning = status.IgnoreServerCertificateValidation;</code></example>
public sealed record HttpClientStatus(
    string Name,
    string BaseAddress,
    TimeSpan Timeout,
    bool RequiresAuthentication,
    bool RequiresHttps,
    bool ConfigurationError,
    string Authentication,
    bool BearerDisabled,
    string AccessToken,
    string ClientCertificate,
    IReadOnlyList<string> TrustedCertificateAuthorities,
    IReadOnlyList<string> SecretKeys,
    bool IgnoreServerCertificateValidation,
    bool ChaosEnabled,
    bool ResilienceEnabled,
    bool MetricsEnabled,
    bool IdempotencyEnabled,
    IReadOnlyList<string> ChaosRules,
    HttpClientTraffic Traffic,
    IReadOnlyList<HttpClientOutcome> History);

/// <summary>Aggregates logical requests and distinct attempts over the retained window. Success rate is a fraction.</summary>
/// <example><code>var latency = traffic.P95Duration?.TotalMilliseconds;</code></example>
public sealed record HttpClientTraffic(
    TimeSpan Window,
    int Requests,
    int Successes,
    double? SuccessRate,
    TimeSpan? MeanDuration,
    TimeSpan? P95Duration,
    bool PartialCoverage,
    int Attempts,
    int Retries,
    int AuthenticationReplays,
    int Recoveries,
    int PartnerFailures,
    int Timeouts,
    int NetworkErrors,
    int CredentialFailures,
    int Throttled,
    string CircuitState,
    IReadOnlyDictionary<int, int> StatusCodes,
    IReadOnlyDictionary<string, int> Simulations,
    TimeSpan RetryDelay,
    int CircuitTransitions);

/// <summary>Describes one completed logical operation, including intermediate injected outcomes.</summary>
/// <example><code>var latest = status.History.LastOrDefault();</code></example>
public sealed record HttpClientOutcome(
    DateTimeOffset CompletedAt,
    string Method,
    int? StatusCode,
    string Outcome,
    TimeSpan Duration,
    int Attempts,
    IReadOnlyList<string> Simulations,
    int Retries,
    int AuthenticationReplays);
