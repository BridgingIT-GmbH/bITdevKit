// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Collections.Frozen;
using Microsoft.Extensions.Logging;

/// <summary>Maintains independent, bounded observations for participating HTTP clients.</summary>
/// <example><code>var overview = clients.GetStatus();</code></example>
public sealed class HttpClientStatusProvider : IHttpClientStatusProvider
{
    private readonly FrozenDictionary<string, HttpClientProfile> profiles;

    /// <summary>Freezes policies and validates dependencies without reading any credential values.</summary>
    /// <example><code>var clients = services.GetRequiredService&lt;HttpClientStatusProvider&gt;();</code></example>
    public HttpClientStatusProvider(IEnumerable<HttpClientRegistration> registrations, IServiceProvider services,
        TimeProvider time, ILogger<HttpClientStatusProvider> logger)
    {
        this.profiles = registrations.ToFrozenDictionary(r => r.name, r => new HttpClientProfile(r, services, time, logger), StringComparer.Ordinal);
    }

    /// <summary>Checks a peer against the named policy and the factory client's base address before resolving credentials.</summary>
    /// <example><code>if (!clients.Approve(name, request, client)) return;</code></example>
    public bool Approve(string name, HttpRequestMessage request, HttpClient client = null) =>
        request != null && this.Find(name) is { invalid: false } profile && profile.Approve(request, client?.BaseAddress);

    /// <summary>Checks whether the named client requires credentials, including a nonblank broadcast secret.</summary>
    /// <example><code>var required = clients.RequiresAuthentication(name);</code></example>
    public bool RequiresAuthentication(string name) => this.Find(name)?.requireAuthentication == true;

    /// <inheritdoc />
    /// <example><code>var result = clients.GetStatus();</code></example>
    public Result<IReadOnlyList<HttpClientStatus>> GetStatus() =>
        Result<IReadOnlyList<HttpClientStatus>>.Success(this.Names().Select(name => this.profiles[name].recorder.Snapshot()).ToArray());

    /// <inheritdoc />
    /// <example><code>var result = clients.GetStatus("shipping");</code></example>
    public Result<HttpClientStatus> GetStatus(string name) => this.Find(name) is { } profile
        ? Result<HttpClientStatus>.Success(profile.recorder.Snapshot())
        : Result<HttpClientStatus>.Failure(new IntegrationError("NotConfigured", "Unknown HTTP client."));

    internal HttpClientProfile Find(string name) => name == null ? null : this.profiles.GetValueOrDefault(name);

    internal string[] Names() => this.profiles.Keys.Order(StringComparer.Ordinal).ToArray();

    /// <summary>Collects attempt and logical request information without retaining transport objects.</summary>
    /// <example><code>var count = clients.GetStatus("shipping").Value.Traffic.Requests;</code></example>
    public sealed class Recorder
    {
        private const int Capacity = 10000;
        private readonly Lock gate = new();
        private readonly Queue<HttpClientOutcome> history = [];
        private readonly BoundedTimeSeries<Sample> samples = new(Capacity, s => s.Outcome.CompletedAt);
        private readonly HttpClientProfile profile;
        private readonly IMetricsService metrics;
        private readonly BoundedTimeSeries<DateTimeOffset> transitions = new(256, t => t);
        private (string Origin, TimeSpan Timeout) observed;
        private DateTimeOffset? overwritten;
        private string circuit = "Closed";

        internal Recorder(HttpClientProfile profile, IMetricsService metrics)
        {
            this.profile = profile;
            this.metrics = metrics;
            this.ObserveClient(profile.address, profile.timeout);
        }

        // Diagnostic data only. Request approval must always use the settings of the sending client.
        internal void ObserveClient(Uri address, TimeSpan timeout)
        {
            var origin = this.profile.address ?? address;
            var sanitized = OriginPolicy.IsValid(origin) ? origin.GetLeftPart(UriPartial.Authority) : null;
            lock (this.gate)
            {
                this.observed = (sanitized, this.profile.hasTimeout ? this.profile.timeout : timeout);
            }
        }

        internal void Transition(string state)
        {
            lock (this.gate)
            {
                this.circuit = state;
                this.transitions.Add(this.profile.time.GetUtcNow());
            }

            this.Measure(() => this.metrics.AddCounter("bdk_httpclients_circuit_transitions", 1, [new("state", state)]));
            this.profile.logger.LogInformation("[HttpClients] Circuit {State} for {ClientName}", state, this.profile.name);
        }

        internal void RecordAttempt(HttpOperation operation, int? status, string outcome, TimeSpan duration)
        {
            if (!operation.record) { return; }

            var synthetic = operation.simulation is not (null or "Latency");
            if (outcome != "Success" && outcome != "Cancelled" && !synthetic && operation.sent)
            {
                operation.partnerFailures++;
            }

            operation.lastTimedOut = outcome == "Timeout";
            if (operation.lastTimedOut) { operation.timeouts++; }

            if (outcome == "NetworkError") { operation.networkErrors++; }

            if (status == 429) { operation.throttled++; }

            var type = operation.simulation ?? "None";
            this.profile.logger.LogInformation(
                "[HttpClients] {ClientName} attempt {Attempt} {Method} {Outcome} {Status} in {DurationMs}ms (simulation={Simulation}, correlation={CorrelationId})",
                this.profile.name, operation.attempts, operation.method, outcome, status, duration.TotalMilliseconds, type, operation.correlationId);
            if (this.metrics == null) { return; }

            this.Measure(() =>
            {
                var tags = Tags(operation, status, outcome, type);
                this.metrics.AddCounter("bdk_httpclients_attempts", 1, tags);
                this.metrics.RecordHistogram("bdk_httpclients_attempt_duration", duration.TotalMilliseconds, "ms", tags);
                if (operation.simulation != null) { this.metrics.AddCounter("bdk_httpclients_simulations", 1, tags); }

                if (outcome != "Success" && outcome != "Cancelled" && !synthetic && operation.sent)
                {
                    this.metrics.AddCounter("bdk_httpclients_partner_failures", 1, tags);
                }

                if (outcome == "Timeout") { this.metrics.AddCounter("bdk_httpclients_timeouts", 1, tags); }

                if (outcome == "NetworkError") { this.metrics.AddCounter("bdk_httpclients_network_errors", 1, tags); }
            });
        }

        internal void CompleteRequest(HttpOperation operation, int? status, string outcome)
        {
            if (!operation.record) { return; }

            if (outcome == "Timeout" && !operation.lastTimedOut) { operation.timeouts++; }

            var item = new HttpClientOutcome(this.profile.time.GetUtcNow(), operation.method, status, outcome,
                this.profile.time.GetElapsedTime(operation.start), operation.attempts, operation.simulations.AsReadOnly(),
                operation.retries, operation.replays);
            var sample = new Sample(item, operation.partnerFailures, operation.timeouts, operation.networkErrors,
                operation.throttled, operation.delays);
            lock (this.gate)
            {
                if (this.history.Count == this.profile.historyLimit && this.profile.historyLimit > 0) { this.history.Dequeue(); }

                if (this.profile.historyLimit > 0) { this.history.Enqueue(item); }

                if (this.samples.Count == Capacity) { this.overwritten = item.CompletedAt; }

                this.samples.Add(sample);
            }

            this.profile.logger.Log(outcome == "Success" ? LogLevel.Information : LogLevel.Warning,
                "[HttpClients] {ClientName} {Method} {Outcome} {Status} after {Attempts} attempts in {DurationMs}ms (correlation={CorrelationId})",
                this.profile.name, item.Method, outcome, status, item.Attempts, item.Duration.TotalMilliseconds, operation.correlationId);
            if (this.metrics == null) { return; }

            this.Measure(() =>
            {
                var tags = Tags(operation, status, outcome, item.Simulations.Count > 0 ? "Affected" : "None");
                this.metrics.AddCounter("bdk_httpclients_requests", 1, tags);
                this.metrics.RecordHistogram("bdk_httpclients_request_duration", item.Duration.TotalMilliseconds, "ms", tags);
                if (outcome != "Success") { this.metrics.AddCounter("bdk_httpclients_failures", 1, tags); }

                if (outcome == "Timeout" && !operation.lastTimedOut) { this.metrics.AddCounter("bdk_httpclients_timeouts", 1, tags); }

                if (sample.Recovered) { this.metrics.AddCounter("bdk_httpclients_recoveries", 1, tags); }

                if (sample.Throttled > 0) { this.metrics.AddCounter("bdk_httpclients_throttled", sample.Throttled, tags); }

                if (item.Retries > 0)
                {
                    this.metrics.AddCounter("bdk_httpclients_retries", item.Retries, tags);
                    this.metrics.RecordHistogram("bdk_httpclients_retry_delay", operation.delays.TotalMilliseconds, "ms", tags);
                }

                if (item.AuthenticationReplays > 0)
                {
                    this.metrics.AddCounter("bdk_httpclients_authentication_replays", item.AuthenticationReplays, tags);
                }
            });
        }

        internal HttpClientStatus Snapshot()
        {
            var client = this.profile;
            var auth = client.auth;
            var now = client.time.GetUtcNow();
            var from = client.window.Ticks > 0 && client.window < now - DateTimeOffset.MinValue ? now - client.window : DateTimeOffset.MinValue;
            IReadOnlyList<Sample> samples;
            IReadOnlyList<HttpClientOutcome> recent;
            bool partial;
            string state;
            int transitionCount;
            (string Origin, TimeSpan Timeout) observed;
            lock (this.gate)
            {
                observed = this.observed;
                samples = this.samples.Query(from, now, Capacity);
                recent = Array.AsReadOnly(this.history.ToArray());
                partial = this.overwritten >= from;
                state = this.circuit;
                transitionCount = this.transitions.Query(from, now, this.transitions.Capacity).Count;
            }

            var durations = samples.Select(s => s.Outcome.Duration).Order().ToArray();
            var succeeded = samples.Count(s => s.Outcome.Outcome == "Success");
            var traffic = new HttpClientTraffic(client.window, samples.Count, succeeded,
                samples.Count == 0 ? null : (double)succeeded / samples.Count,
                durations.Length == 0 ? null : TimeSpan.FromTicks((long)durations.Average(t => t.Ticks)),
                durations.Length == 0 ? null : SampleStatistics.NearestRank(durations, 0.95),
                partial, samples.Sum(s => s.Outcome.Attempts), samples.Sum(s => s.Outcome.Retries),
                samples.Sum(s => s.Outcome.AuthenticationReplays), samples.Count(s => s.Recovered),
                samples.Sum(s => s.PartnerFailures), samples.Sum(s => s.Timeouts), samples.Sum(s => s.NetworkErrors),
                samples.Count(s => s.Outcome.Outcome is "CredentialFailure" or "SecretUnavailable" or "SecretsNotReady" or "CircularDependency"),
                samples.Sum(s => s.Throttled), state,
                samples.Where(s => s.Outcome.StatusCode.HasValue).CountBy(s => s.Outcome.StatusCode.Value).ToFrozenDictionary(),
                samples.SelectMany(s => s.Outcome.Simulations).CountBy(s => s).ToFrozenDictionary(),
                TimeSpan.FromTicks(samples.Sum(s => s.Delay.Ticks)), transitionCount);

            var schemes = new List<string>();
            if (auth.key != null) { schemes.Add(auth.key.Location == ApiKeyLocation.Query ? "API key (query)" : "API key"); }

            if (auth.authorization?.Password != null) { schemes.Add("Basic"); }

            if (auth.authorization?.Token != null) { schemes.Add(client.disabledBearer ? "Bearer disabled" : "Bearer"); }

            if (auth.certificate != null) { schemes.Add("Mutual TLS"); }

            if (client.sharedSecret) { schemes.Add("Shared secret"); }

            var keys = new[] { auth.key?.Value.Secret, auth.authorization?.Password?.Secret }.OfType<string>().Distinct().ToArray();
            return new HttpClientStatus(client.name, observed.Origin, observed.Timeout, client.requireAuthentication, client.requireHttps, client.invalid,
                schemes.Count == 0 ? "Anonymous" : string.Join(", ", schemes),
                client.disabledBearer, auth.authorization?.Token, auth.certificate, Array.AsReadOnly(client.roots), Array.AsReadOnly(keys),
                client.bypass, client.chaos.enabled, client.resilience.enabled || client.hostResilience, client.metrics,
                client.idempotency, client.chaos.Describe(), traffic, recent);
        }

        private void Measure(Action record)
        {
            if (this.metrics == null) { return; }

            try { record(); }
            catch (Exception)
            {
                // Optional telemetry cannot change the operation outcome or strand a response.
            }
        }

        private static MetricTag[] Tags(HttpOperation operation, int? status, string outcome, string simulation) =>
            [new("method", operation.method), new("status", status is >= 100 and < 600 ? $"{status / 100}xx" : "none"),
                new("outcome", outcome), new("simulation", simulation)];

        private sealed record Sample(HttpClientOutcome Outcome, int PartnerFailures, int Timeouts, int NetworkErrors, int Throttled, TimeSpan Delay)
        {
            /// <summary>Gets whether a later attempt completed the operation successfully.</summary>
            /// <example><code>var recovered = sample.Recovered;</code></example>
            public bool Recovered => this.Outcome.Outcome == "Success" && this.Outcome.Attempts > 1;
        }
    }
}
