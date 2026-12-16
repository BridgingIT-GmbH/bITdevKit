// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Shares one acquisition per host and purpose while allowing callers to cancel their own waits.</summary>
/// <example><code>var result = await provider.GetAsync("shipping-token", cancellationToken);</code></example>
public sealed partial class AccessTokenProvider : IAccessTokenProvider, IAccessTokenStatusProvider
{
    private readonly Dictionary<string, Entry> entries;
    private readonly TimeProvider clock;
    private readonly TokenSources sources;
    private readonly TokenTelemetry telemetry;
    private readonly IServiceProvider services;
    private readonly CancellationToken stopping;

    /// <summary>Freezes the host's registrations without contacting any issuer.</summary>
    /// <example><code>var provider = services.GetRequiredService&lt;IAccessTokenProvider&gt;();</code></example>
    public AccessTokenProvider(AccessTokensBuilder builder, IServiceProvider services, TokenSources sources, TimeProvider clock)
    {
        this.services = services;
        this.sources = sources;
        this.clock = clock;
        this.stopping = services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? default;
        this.telemetry = new TokenTelemetry(services.GetService<ILogger<AccessTokenProvider>>(), builder.Metrics ? services.GetService<IMetricsService>() : null);
        this.entries = builder.Resolve().ToDictionary(r => r.Name, r => new Entry(r), StringComparer.OrdinalIgnoreCase);
        foreach (var entry in this.entries.Values)
        {
            entry.Registration.Validate(services);
            this.telemetry.Configuration(entry.Registration);
        }
    }

    /// <inheritdoc />
    /// <example><code>var token = await provider.GetAsync("shipping");</code></example>
    public Task<Result<AccessToken>> GetAsync(string name, CancellationToken cancellationToken = default) =>
        this.RequestAsync(name, "demand", cancellationToken);

    /// <inheritdoc />
    /// <example><code>var refreshed = await provider.RenewAsync("shipping");</code></example>
    public Task<Result<AccessToken>> RenewAsync(string name, CancellationToken cancellationToken = default) =>
        this.RequestAsync(name, "manual", cancellationToken);

    /// <inheritdoc />
    /// <example><code>await provider.InvalidateAsync("shipping");</code></example>
    public Task<Result> InvalidateAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (this.Find(name, out var entry) is { } code)
        {
            return Task.FromResult(Result.Failure(TokenSources.Error(code)));
        }

        lock (entry.Gate)
        {
            entry.Retire();
        }

        this.telemetry.Invalidate(name, "manual");
        return Task.FromResult(Result.Success());
    }

    /// <inheritdoc />
    /// <example><code>var refreshed = await provider.RejectAsync("shipping", sent);</code></example>
    public Task<Result<AccessToken>> RejectAsync(string name, AccessToken rejected, bool simulated = false, bool renew = true, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (this.Find(name, out var entry) is { } code)
        {
            return Task.FromResult(TokenSources.Failure(code));
        }

        if (rejected == null)
        {
            return Task.FromResult(TokenSources.Failure("UnusableToken"));
        }

        this.telemetry.Rejection(name, simulated);
        var retired = false;
        lock (entry.Gate)
        {
            if (!simulated && ReferenceEquals(rejected, entry.Token))
            {
                entry.Retire(cancelPublication: false);
                entry.Rejected = Fingerprint(rejected);
                entry.Failure = "Rejected";
                entry.UnresolvedFailure = true;
                retired = true;
            }
        }

        if (retired)
        {
            this.telemetry.Invalidate(name, "rejection");
        }

        return renew ? this.RequestAsync(name, simulated ? "simulation" : "rejection", cancellationToken)
            : Task.FromResult(TokenSources.Failure("Rejected"));
    }

    internal void RecordReplay() => this.telemetry.Replay();

    internal bool HasBackgroundRenewals() =>
        this.entries.Values.Any(entry => entry.Registration is { Enabled: true, Background: true, Invalid: null });

    internal Task RenewDueAsync(CancellationToken cancellationToken)
    {
        var due = this.entries.Values.Where(entry =>
        {
            lock (entry.Gate)
            {
                var now = this.clock.GetUtcNow();
                return entry.Registration.Background && entry.Token != null && entry.Flight == null &&
                    entry.RenewAt <= now && !(entry.RetryAt > now) && entry.Failure != "CircularDependency";
            }
        });

        return Task.WhenAll(due.Select(entry => this.RequestAsync(entry.Registration.Name, "background", cancellationToken)));
    }

    private static byte[] Fingerprint(AccessToken token) => SHA256.HashData(Encoding.UTF8.GetBytes(token.Value));

    private string Find(string name, out Entry entry)
    {
        if (!this.entries.TryGetValue(name ?? "", out entry))
        {
            return "UnknownRegistration";
        }

        return !entry.Registration.Enabled ? "Disabled" : entry.Registration.Invalid != null ? "ConfigurationError" : null;
    }

    private bool CurrentBinding(AccessToken token)
    {
        if (token?.CertificateName == null)
        {
            return true;
        }

        var certificates = this.services.GetService<ICertificateStatusProvider>();
        if (certificates == null)
        {
            return true; // An external provider may expose only leases. Dispatch still compares the leased generation.
        }

        var status = certificates.GetStatus(token.CertificateName);
        return status.IsSuccess && status.Value.IsAvailable && status.Value.Generation == token.CertificateGeneration;
    }

    private async Task<Result<AccessToken>> RequestAsync(string name, string trigger, CancellationToken cancellationToken)
    {
        var outcome = "blocked";
        var knownName = "unknown";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = this.Find(name, out var entry);
            knownName = entry?.Registration.Name ?? knownName;
            if (code != null)
            {
                return TokenSources.Failure(code);
            }

            name = entry.Registration.Name;
            using var chain = LookupChain.Enter("AccessTokens", name);
            if (chain == null)
            {
                return Result<AccessToken>.Failure(LookupChain.Cycle());
            }

            var simulated = trigger == "simulation";
            TaskCompletionSource<Result<AccessToken>> flight;
            var owner = false;
            var retry = false;
            var operation = "acquire";
            lock (entry.Gate)
            {
                var now = this.clock.GetUtcNow();
                if (!simulated && !this.CurrentBinding(entry.Token))
                {
                    entry.Retire(cancelPublication: false);
                    this.telemetry.Invalidate(name, "rotation");
                    trigger = "rotation";
                }

                if (trigger is "demand" or "rejection")
                {
                    if (entry.Token?.ExpiresAt > now && (trigger == "rejection" || entry.RenewAt > now || entry.RetryAt > now || entry.Failure == "CircularDependency"))
                    {
                        outcome = "hit";
                        return entry.Token;
                    }

                    if (entry.Failure == "CircularDependency" || entry.RetryAt > now)
                    {
                        return TokenSources.Failure(entry.Failure);
                    }
                }

                flight = simulated ? null : entry.Flight;
                if (flight == null)
                {
                    owner = true;
                    flight = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!simulated)
                    {
                        entry.Flight = flight;
                    }

                    if (entry.Token != null || trigger is not "demand")
                    {
                        operation = "renew";
                        retry = entry.RetryAt.HasValue;
                    }
                }

                outcome = !owner ? "joined" : operation == "renew" ? "renewal" : "miss";
            }

            this.telemetry.Wait(name, outcome);
            if (owner)
            {
                _ = this.AcquireAsync(entry, flight, operation, trigger, retry);
            }

            var result = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess && result.Value.ExpiresAt <= this.clock.GetUtcNow())
            {
                outcome = "failed";
                return TokenSources.Failure("Expired");
            }

            if (result.IsFailure && trigger == "demand" && !result.Errors.OfType<IntegrationError>().Any(e => e.Code == "Invalidated"))
            {
                lock (entry.Gate)
                {
                    if (entry.Token?.ExpiresAt > this.clock.GetUtcNow() && this.CurrentBinding(entry.Token))
                    {
                        outcome = "fallback";
                        return entry.Token;
                    }
                }
            }

            outcome = result.IsFailure ? "failed" : outcome;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            this.telemetry.Request(knownName, outcome);
        }
    }

    private async Task AcquireAsync(Entry entry, TaskCompletionSource<Result<AccessToken>> flight, string operation, string trigger, bool retry)
    {
        var registration = entry.Registration;
        using var timeout = new CancellationTokenSource(registration.Timeout, this.clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, this.stopping);
        var simulated = trigger == "simulation";
        long started;
        AccessTokenAttempt attempt;
        Result<AccessToken> result;
        for (var index = 0; ; index++)
        {
            started = this.clock.GetTimestamp();
            attempt = new AccessTokenAttempt(Guid.NewGuid(), this.clock.GetUtcNow(), default, operation, trigger, null, null);
            this.telemetry.BeginAttempt(registration, attempt, retry);
            try
            {
                var token = budget.Token;
                var work = Task.Run(() => this.sources.AcquireAsync(registration, token), token);
                result = await work.WaitAsync(token).ConfigureAwait(false);
                if (result.IsFailure || this.CurrentBinding(result.Value))
                {
                    break;
                }

                result = TokenSources.Failure("CertificateChanged");
                lock (entry.Gate)
                {
                    // Retry at most once inside the original flight and budget. A retired flight may never publish.
                    if (index != 0 || !ReferenceEquals(entry.Flight, flight))
                    {
                        break;
                    }

                    attempt = attempt with { Duration = this.clock.GetElapsedTime(started), Outcome = "invalidated", Failure = "CertificateChanged" };
                    entry.History.Add(attempt);
                }

                this.telemetry.CompleteAttempt(registration, attempt, null, null, null, false);
                this.telemetry.Invalidate(registration.Name, "rotation");
                operation = "renew";
                trigger = "rotation";
                retry = true;
            }
            catch (Exception exception)
            {
                result = TokenSources.Failure(exception switch
                {
                    OperationCanceledException or TimeoutException => "Timeout",
                    OutboundRequestException { Code: "CircularDependency" } => "CircularDependency",
                    HttpRequestException => "NetworkError",
                    _ => "SourceFailure"
                });
                break;
            }
        }

        var recovery = false;
        DateTimeOffset? expiresAt;
        DateTimeOffset? renewAt;
        DateTimeOffset? retryAt;
        lock (entry.Gate)
        {
            var now = this.clock.GetUtcNow();
            var superseded = !simulated && !ReferenceEquals(entry.Flight, flight);
            if (superseded)
            {
                result = TokenSources.Failure("Invalidated");
            }
            else if (!simulated)
            {
                entry.Flight = null;
                if (result.IsSuccess && entry.Rejected != null && CryptographicOperations.FixedTimeEquals(Fingerprint(result.Value), entry.Rejected))
                {
                    result = TokenSources.Failure("Rejected");
                }

                if (result.IsSuccess)
                {
                    recovery = entry.Failure != null;
                    entry.Publish(result.Value, now);
                }
                else
                {
                    entry.Failure = result.Errors.OfType<IntegrationError>().First().Code;
                    entry.UnresolvedFailure |= entry.Failure is not ("SecretsNotReady" or "SecretUnavailable");
                    if (entry.Token != null && entry.Failure is not ("SecretsNotReady" or "CircularDependency" or "CertificateChanged"))
                    {
                        entry.RetryAt = TokenRenewalWorker.ScheduleRetry(now, entry.Failures++);
                    }
                    else
                    {
                        entry.RetryAt = null;
                    }
                }
            }

            expiresAt = simulated ? result.Value?.ExpiresAt : entry.Token?.ExpiresAt;
            renewAt = simulated ? null : entry.RenewAt;
            retryAt = simulated ? null : entry.RetryAt;
            attempt = attempt with
            {
                Duration = this.clock.GetElapsedTime(started),
                Failure = result.Errors.OfType<IntegrationError>().FirstOrDefault()?.Code,
                Outcome = superseded ? "invalidated" : result.IsSuccess ? "success" : expiresAt > now && !simulated ? "fallback" : "failed"
            };
            entry.History.Add(attempt);
        }

        this.telemetry.CompleteAttempt(registration, attempt, expiresAt, renewAt, retryAt, recovery);
        flight.TrySetResult(result);
    }

    private sealed class Entry(AccessTokenRegistration registration)
    {
        public readonly AccessTokenRegistration Registration = registration;
        public readonly Lock Gate = new();
        public readonly BoundedTimeSeries<AccessTokenAttempt> History = new(64, attempt => attempt.StartedAt);
        public AccessToken Token;
        public byte[] Rejected;
        public DateTimeOffset? AcquiredAt;
        public DateTimeOffset? RenewAt;
        public DateTimeOffset? RetryAt;
        public string Failure;
        public bool UnresolvedFailure;
        public int Failures;
        public TaskCompletionSource<Result<AccessToken>> Flight;

        public void Retire(bool cancelPublication = true)
        {
            if (cancelPublication)
            {
                this.Flight = null;
            }

            this.Token = null;
            this.AcquiredAt = this.RenewAt = this.RetryAt = null;
            this.Failure = null;
            this.UnresolvedFailure = false;
            this.Failures = 0;
        }

        public void Publish(AccessToken token, DateTimeOffset now)
        {
            this.Retire();
            this.Token = token;
            this.Rejected = null;
            this.AcquiredAt = now;
            var window = TimeSpan.FromTicks(Math.Min((token.ExpiresAt - now).Ticks / 10, TimeSpan.FromMinutes(5).Ticks));
            this.RenewAt = token.ExpiresAt - window;
        }
    }
}
