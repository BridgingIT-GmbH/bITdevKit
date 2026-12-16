// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Shares certificate work per name and keeps displaced generations alive for outstanding leases.</summary>
/// <example><code>using var lease = await certificates.GetRequiredAsync("partner");</code></example>
public sealed partial class CertificateProvider : ICertificateProvider, ICertificateBindingProvider,
    ICertificateOperations, ICertificateStatusProvider, ISecretConsumerSource, IDisposable
{
    private readonly Dictionary<string, Entry> entries;
    private readonly IServiceProvider services;
    private readonly TimeProvider time;
    private readonly CertificateMetrics metrics;
    private readonly ILogger logger;
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationTokenRegistration shutdown;
    private readonly CancellationToken stopped;
    private int disposed;

    /// <summary>Freezes the host definitions without contacting any certificate source.</summary>
    /// <example><code>var provider = services.GetRequiredService&lt;ICertificateProvider&gt;();</code></example>
    public CertificateProvider(IServiceProvider services, CertificatesBuilder builder, TimeProvider time,
        ILogger<CertificateProvider> logger = null, IHostApplicationLifetime lifetime = null)
    {
        this.services = services;
        this.time = time;
        this.logger = logger ?? NullLogger<CertificateProvider>.Instance;
        this.stopped = this.stopping.Token;
        this.entries = builder.Freeze(services).ToDictionary(x => x.name, x => new Entry(x), StringComparer.OrdinalIgnoreCase);
        this.metrics = new CertificateMetrics(services, builder.metrics);
        this.metrics.PublishStatus(this);
        this.shutdown = lifetime?.ApplicationStopping.Register(this.Dispose) ?? default;
    }

    /// <inheritdoc />
    /// <example><code>bindings.Changed += RefreshBoundKeys;</code></example>
    public event Action<string> Changed;

    IEnumerable<SecretConsumer> ISecretConsumerSource.GetConsumers()
    {
        foreach (var entry in this.entries.Values)
        {
            var settings = entry.Settings;
            var material = settings.source.Kind == "Secrets" ? settings.source.Input : null;
            if (!string.IsNullOrWhiteSpace(material)) { yield return new SecretConsumer(material, "Certificates", settings.name); }

            if (!string.IsNullOrWhiteSpace(settings.password.Secret) && !string.Equals(material, settings.password.Secret, StringComparison.OrdinalIgnoreCase))
            {
                yield return new SecretConsumer(settings.password.Secret, "Certificates", settings.name);
            }
        }
    }

    /// <inheritdoc />
    /// <example><code>var result = await provider.GetAsync("client");</code></example>
    public Task<Result<CertificateLease>> GetAsync(string name, CancellationToken cancellationToken = default)
        => this.AcquireAsync(name, false, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var archived = await bindings.GetForDecryptionAsync("previous");</code></example>
    public Task<Result<CertificateLease>> GetForDecryptionAsync(string name, CancellationToken cancellationToken = default)
        => this.AcquireAsync(name, true, cancellationToken);

    /// <summary>Stops shared loads and releases the registry's interest in every active generation.</summary>
    /// <example><code>provider.Dispose();</code></example>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0) { return; }

        this.shutdown.Unregister();
        this.stopping.Cancel();
        this.wake.Writer.TryWrite(true);
        foreach (var entry in this.entries.Values)
        {
            IDisposable[] subscriptions;
            lock (entry.Gate)
            {
                subscriptions = entry.Subscriptions.ToArray();
                entry.Subscriptions.Clear();
                if (entry.Current != null)
                {
                    entry.Current.Release();
                    entry.Current = null;
                }
                else if (entry.Settings.source.Kind == "Memory" && entry.Settings.ownership == CertificateOwnership.Owned
                    && !entry.FixedReleased && entry.InFlight == null)
                {
                    entry.Settings.source.Certificate?.Dispose();
                    entry.FixedReleased = true;
                }
            }

            // Unsubscribing can wait for a callback that also needs the entry lock.
            foreach (var subscription in subscriptions) { this.Unsubscribe(entry, subscription); }
        }

        this.stopping.Dispose();
    }

    private async Task<Result<CertificateLease>> AcquireAsync(string name, bool decrypt, CancellationToken cancellationToken)
    {
        var outcome = "failure";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var scope = LookupChain.Enter("Certificates", name);
            if (scope == null) { return Result<CertificateLease>.Failure(LookupChain.Cycle()); }

            if (!this.entries.TryGetValue(name ?? string.Empty, out var entry))
            {
                return Result<CertificateLease>.Failure(CertificateSources.Error("UnknownCertificate"));
            }

            var historical = entry.Settings.purposes.Contains(CertificatePurpose.HistoricalDecryption);
            if (historical && !decrypt || decrypt && !historical && !entry.Settings.purposes.Contains(CertificatePurpose.Decryption))
            {
                return Result<CertificateLease>.Failure(CertificateSources.Error("CertificateUsageDenied"));
            }

            Task<CertificateStatus> first = null;
            lock (entry.Gate)
            {
                entry.Acquisitions++;
                if (entry.Current == null && (entry.LastAttempt == null || entry.InFlight != null))
                {
                    first = this.StartLocked(entry);
                }
            }

            if (first != null) { await first.WaitAsync(cancellationToken).ConfigureAwait(false); }

            bool datesChanged;
            lock (entry.Gate) { datesChanged = this.ObserveValidityLocked(entry, this.time.GetUtcNow()); }

            if (datesChanged) { this.metrics.PublishStatus(this); }

            var result = this.ValidateCurrent(entry, true, cancellationToken);
            if (result.IsSuccess)
            {
                this.metrics.ChangeLeases(1);
                outcome = "success";
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            this.metrics.RecordAcquisition(outcome);
        }
    }

    private Result<CertificateLease> ValidateCurrent(Entry entry, bool acquire, CancellationToken cancellationToken)
    {
        while (true)
        {
            Generation generation;
            lock (entry.Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (this.stopped.IsCancellationRequested) { return Result<CertificateLease>.Failure(CertificateSources.Error("HostStopping")); }

                generation = entry.Current;
                if (generation == null || (acquire && entry.Settings.strict && entry.LastAttempt?.ErrorCode != null))
                {
                    return Result<CertificateLease>.Failure(CertificateSources.Error(entry.LastAttempt?.ErrorCode ?? "CertificateNotLoaded"));
                }

                // Pin before running application rules outside the registry lock.
                generation.References++;
            }

            var failures = CertificateValidator.Validate(entry.Settings, generation.Certificate, this.time.GetUtcNow());
            Result<CertificateLease> result;
            bool changed;
            lock (entry.Gate)
            {
                if (!ReferenceEquals(entry.Current, generation) || cancellationToken.IsCancellationRequested)
                {
                    generation.Release();
                    continue;
                }

                changed = this.ObserveValidityLocked(entry, this.time.GetUtcNow());
                entry.CurrentFailures = failures;
                if (failures.Length != 0 || !this.IsAvailableLocked(entry))
                {
                    generation.Release();
                    result = Result<CertificateLease>.Failure(CertificateSources.Error(
                        failures.Length != 0 ? "CertificateValidationFailed" : entry.LastAttempt?.ErrorCode ?? "CertificateValidationFailed"));
                }
                else if (!acquire)
                {
                    generation.Release();
                    result = Result<CertificateLease>.Success();
                }
                else
                {
                    var lease = new CertificateLease(entry.Settings.name, generation.Certificate, entry.Settings.source.Kind,
                        entry.Version, () => this.Release(entry, generation));
                    entry.Leases++;
                    result = Result<CertificateLease>.Success(lease);
                }
            }

            if (changed) { this.metrics.PublishStatus(this); }

            return result;
        }
    }

    private void Release(Entry entry, Generation generation)
    {
        lock (entry.Gate)
        {
            entry.Leases--;
            generation.Release();
        }

        this.metrics.ChangeLeases(-1);
    }

    private Task<CertificateStatus> StartLocked(Entry entry)
    {
        if (entry.InFlight != null) { return entry.InFlight; }

        if (this.stopped.IsCancellationRequested)
        {
            return Task.FromResult(this.SnapshotLocked(entry) with { ErrorCode = "HostStopping", LastOutcome = "Failed" });
        }

        var completion = new TaskCompletionSource<CertificateStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        entry.InFlight = completion.Task;
        _ = this.AttemptAsync(entry, completion);
        return completion.Task;
    }

    private async Task AttemptAsync(Entry entry, TaskCompletionSource<CertificateStatus> completion)
    {
        // Always leave the lock before invoking a user source, publishing telemetry or signalling another integration.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var settings = entry.Settings;
        var started = this.time.GetTimestamp();
        var reload = entry.LastAttempt != null;
        if (!reload) { this.ObserveChanges(entry); }

        CertificateCandidate candidate;
        if (settings.error != null)
        {
            candidate = new(Error: settings.error);
        }
        else
        {
            using var deadline = new CancellationDeadline(settings.timeout, this.time);
            using var stoppingRegistration = this.stopped.Register(deadline.Cancel);
            var token = deadline.Token;
            var loading = Task.Run(() => CertificateSources.LoadAsync(settings, this.services, this.time, reload, token));
            try
            {
                candidate = await loading.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                candidate = new(Error: this.stopped.IsCancellationRequested ? "HostStopping" : "CertificateTimeout");
                _ = RetireLateAsync(entry, loading);
            }
            catch (Exception)
            {
                candidate = new(Error: "CertificateLoadFailed");
            }
        }

        var now = this.time.GetUtcNow();
        var duration = this.time.GetElapsedTime(started);
        bool rotated = false, recovered = false, changed = false;
        CertificateStatus report;
        CertificateAttempt attempt;
        lock (entry.Gate)
        {
            if (this.stopped.IsCancellationRequested)
            {
                candidate = candidate with { Error = "HostStopping" };
            }
            else if (candidate.Error == null && candidate.Details != null)
            {
                // Validation may have crossed a UTC boundary while waiting on a chain or a custom check.
                var validity = CertificateValidator.GetValidity(settings, candidate.Details, now);
                if (validity == CertificateValidity.NotYetValid ||
                    validity == CertificateValidity.Expired && !settings.purposes.Contains(CertificatePurpose.HistoricalDecryption))
                {
                    candidate = candidate with { Error = "CertificateValidationFailed", Failures = [validity.ToString()] };
                }
            }

            var previouslyFailed = entry.LastAttempt?.ErrorCode;
            var previous = entry.Current;
            string outcome;
            entry.LastFailures = candidate.Failures ?? [];
            if (candidate.Error != null)
            {
                outcome = candidate.Error switch
                {
                    "CertificateMissing" => "Missing",
                    "SecretsNotReady" => "Deferred",
                    _ => "Failed"
                };
                if (previous == null && candidate.Details != null) { entry.Details = candidate.Details; }

                entry.LastFailureAt = now;
                entry.LastFailure = candidate.Error;
                entry.Failures++;
                entry.NextCheck = NextRetry(settings, now, entry.Failures, candidate.Error);
                DiscardLocked(entry, candidate.Certificate);
            }
            else
            {
                changed = previous == null || entry.Details.Thumbprint != candidate.Details.Thumbprint
                    || entry.Details.HasPrivateKey != candidate.Details.HasPrivateKey;
                rotated = previous != null && changed;
                recovered = previous != null && previouslyFailed != null;
                outcome = previous == null ? "Loaded" : rotated ? "Rotated" : "Unchanged";
                if (changed)
                {
                    entry.Version++;
                    entry.Current = new Generation(candidate.Certificate, settings.ownership == CertificateOwnership.Owned);
                    entry.Details = candidate.Details;
                    previous?.Release();
                }
                else
                {
                    DiscardLocked(entry, candidate.Certificate);
                }

                entry.CurrentFailures = [];
                if (rotated) { entry.LastReplacedAt = now; }

                if (previouslyFailed != null) { entry.LastRecoveredAt = now; }

                entry.LastLoadedAt = now;
                entry.Failures = 0;
                entry.NextCheck = settings.automatic && settings.poll ? now + settings.interval : null;
            }

            attempt = new CertificateAttempt(now, outcome, candidate.Error, duration);
            entry.LastAttempt = attempt;
            if (reload)
            {
                if (entry.History.Count == 64) { entry.History.Dequeue(); }

                entry.History.Enqueue(attempt);
            }

            entry.InFlight = null;
            if (attempt.ErrorCode != "CircularDependency" && (entry.RefreshPending || entry.Ready && attempt.ErrorCode == "SecretsNotReady"))
            {
                entry.NextCheck = now;
            }

            entry.RefreshPending = entry.Ready = false;
            this.ObserveValidityLocked(entry, now);
            report = this.SnapshotLocked(entry);
            if (candidate.Error != previouslyFailed || changed)
            {
                this.Log(report.IsAvailable ? candidate.Error != null ? LogLevel.Warning : LogLevel.Information : LogLevel.Error,
                    settings, reload ? "reload" : "load", outcome, candidate.Error ?? (previouslyFailed != null ? "Recovered" : "Success"));
            }
        }

        this.metrics.RecordAttempt(reload ? "reload" : "load", report.Source, attempt, rotated, recovered);
        this.metrics.PublishStatus(this);
        completion.TrySetResult(report);
        this.wake.Writer.TryWrite(true);
        if (changed && this.Changed != null)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state => state.Provider.Notify(state.Name), (Provider: this, Name: settings.name), false);
        }
    }

    private void Notify(string name)
    {
        foreach (var callback in Delegate.EnumerateInvocationList(this.Changed))
        {
            try { callback(name); }
            catch (Exception) { this.Log(LogLevel.Warning, this.entries[name].Settings, "notify", "Failed", "ObserverFailure"); }
        }
    }

    private static DateTimeOffset? NextRetry(CertificateBuilder settings, DateTimeOffset now, int failures, string error)
    {
        if (!settings.automatic || settings.error != null || error is "CircularDependency" or "HostStopping") { return null; }

        var factor = Math.Pow(2, Math.Min(failures - 1, 30));
        var jitter = failures == 1 ? 1 : 0.8 + (Random.Shared.NextDouble() * 0.4);
        return now + TimeSpan.FromTicks((long)Math.Min(settings.maximumRetry.Ticks, settings.retry.Ticks * factor * jitter));
    }

    private static async Task RetireLateAsync(Entry entry, Task<CertificateCandidate> loading)
    {
        try
        {
            var late = await loading.ConfigureAwait(false);
            lock (entry.Gate) { DiscardLocked(entry, late.Certificate); }
        }
        catch (Exception) { /* Observe failed late tasks without exposing their exceptions. */ }
    }

    private static void DiscardLocked(Entry entry, X509Certificate2 certificate)
    {
        if (certificate != null && entry.Settings.ownership == CertificateOwnership.Owned && !ReferenceEquals(certificate, entry.Current?.Certificate))
        {
            if (ReferenceEquals(certificate, entry.Settings.source.Certificate))
            {
                if (entry.FixedReleased) { return; }

                entry.FixedReleased = true;
            }

            certificate.Dispose();
        }
    }

    private sealed class Generation(X509Certificate2 certificate, bool owned)
    {
        public readonly X509Certificate2 Certificate = certificate;
        public int References = 1;

        public void Release()
        {
            if (--this.References == 0 && owned) { this.Certificate.Dispose(); }
        }
    }

    private sealed class Entry(CertificateBuilder settings)
    {
        public readonly Lock Gate = new();
        public readonly CertificateBuilder Settings = settings;
        public readonly Queue<CertificateAttempt> History = new(64);
        public Task<CertificateStatus> InFlight;
        public Generation Current;
        public CertificateDetails Details;
        public CertificateValidity Validity;
        public CertificateAttempt LastAttempt;
        public DateTimeOffset? LastLoadedAt, LastReplacedAt, LastRecoveredAt, LastFailureAt, NextCheck;
        public string LastFailure;
        public string[] LastFailures = [], CurrentFailures = [];
        public int Failures, Leases;
        public long Version, Acquisitions;
        public bool FixedReleased;
        public readonly List<IDisposable> Subscriptions = [];
        public bool RefreshPending, Ready;
    }
}
