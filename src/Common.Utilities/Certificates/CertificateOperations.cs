// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Threading.Channels;

/// <summary>Shares manual actions, scheduled retries and source notifications through the same admission path.</summary>
/// <example><code>var result = await operations.ReloadAsync("partner");</code></example>
public sealed partial class CertificateProvider
{
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);

    /// <inheritdoc />
    /// <example><code>await operations.LoadAsync("partner");</code></example>
    public Task<Result<CertificateStatus>> LoadAsync(string name, CancellationToken cancellationToken = default)
        => this.OperateAsync(name, "load", cancellationToken);

    /// <inheritdoc />
    /// <example><code>await operations.ReloadAsync("partner");</code></example>
    public Task<Result<CertificateStatus>> ReloadAsync(string name, CancellationToken cancellationToken = default)
        => this.OperateAsync(name, "reload", cancellationToken);

    /// <inheritdoc />
    /// <example><code>await operations.RetryAsync("partner");</code></example>
    public Task<Result<CertificateStatus>> RetryAsync(string name, CancellationToken cancellationToken = default)
        => this.OperateAsync(name, "retry", cancellationToken);

    /// <inheritdoc />
    /// <example><code>await operations.ValidateAsync("partner");</code></example>
    public Task<Result<CertificateStatus>> ValidateAsync(string name, CancellationToken cancellationToken = default)
        => this.OperateAsync(name, "validate", cancellationToken);

    /// <inheritdoc />
    /// <example><code>var outcomes = await operations.ReloadAllAsync();</code></example>
    public async Task<Result<IReadOnlyList<CertificateStatus>>> ReloadAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reports = await Task.WhenAll(this.entries.Keys.Select(async name =>
        {
            var outcome = await this.OperateAsync(name, "batch", cancellationToken).ConfigureAwait(false);
            return outcome.Value ?? this.GetStatus(name).Value with { LastOutcome = "Skipped" };
        })).ConfigureAwait(false);
        return Result<IReadOnlyList<CertificateStatus>>.Success(Array.AsReadOnly(reports));
    }

    internal Task LoadStartupAsync(CancellationToken cancellationToken) => Task.WhenAll(this.entries.Values
        .Where(x => x.Settings.mode == CertificateLoadingMode.OnStartup || x.Settings.error != null)
        .Select(x => this.OperateAsync(x.Settings.name, "startup", cancellationToken)));

    internal async Task WaitForWorkAsync(DateTimeOffset nextDates, CancellationToken cancellationToken)
    {
        var next = nextDates;
        foreach (var entry in this.entries.Values)
        {
            lock (entry.Gate)
            {
                if (entry.InFlight == null && entry.NextCheck < next) { next = entry.NextCheck.Value; }
            }
        }

        var delay = next - this.time.GetUtcNow();
        if (delay <= TimeSpan.Zero) { return; }

        using var deadline = new CancellationDeadline(delay, this.time);
        using var registration = cancellationToken.Register(deadline.Cancel);
        if (this.time.GetUtcNow() >= next) { return; }

        try { await this.wake.Reader.ReadAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    internal void RunScheduled()
    {
        var now = this.time.GetUtcNow();
        foreach (var entry in this.entries.Values)
        {
            lock (entry.Gate)
            {
                if (entry.InFlight != null) { continue; }

                if (entry.NextCheck <= now || entry.LastAttempt == null && entry.Settings.mode == CertificateLoadingMode.InBackground)
                {
                    using var scope = LookupChain.Enter("Certificates", entry.Settings.name);
                    if (scope != null) { _ = this.StartLocked(entry); }
                }
            }
        }
    }

    private async Task<Result<CertificateStatus>> OperateAsync(string name, string operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = LookupChain.Enter("Certificates", name);
        if (scope == null) { return Result<CertificateStatus>.Failure(LookupChain.Cycle()); }

        if (!this.entries.TryGetValue(name ?? string.Empty, out var entry))
        {
            return Result<CertificateStatus>.Failure(CertificateSources.Error("UnknownCertificate"));
        }

        if (operation == "validate")
        {
            var validation = this.ValidateCurrent(entry, false, cancellationToken);
            return validation.IsFailure ? Result<CertificateStatus>.Failure().WithErrors(validation.Errors) : this.GetStatus(name);
        }

        Task<CertificateStatus> attempt;
        lock (entry.Gate)
        {
            var eligible = operation switch
            {
                "startup" => entry.LastAttempt == null,
                "load" => entry.Settings.mode == CertificateLoadingMode.OnDemand && entry.LastAttempt == null,
                "retry" => entry.LastAttempt?.ErrorCode != null && entry.Settings.source.Kind != "Memory",
                _ => entry.Settings.source.Kind != "Memory" && (entry.LastAttempt != null || entry.InFlight != null)
            };
            if (!eligible) { return Result<CertificateStatus>.Failure(CertificateSources.Error("CertificateActionUnavailable")); }

            attempt = this.StartLocked(entry);
        }

        var report = await attempt.WaitAsync(cancellationToken).ConfigureAwait(false);
        return report.ErrorCode != null
            ? Result<CertificateStatus>.Failure(report).WithError(CertificateSources.Error(report.ErrorCode))
            : Result<CertificateStatus>.Success(report);
    }
}
