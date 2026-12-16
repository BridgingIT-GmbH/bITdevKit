// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

/// <summary>Projects local observations into immutable certificate snapshots.</summary>
/// <example><code>var states = statuses.GetAll().Value;</code></example>
public sealed partial class CertificateProvider
{
    /// <inheritdoc />
    /// <example><code>var states = statuses.GetAll().Value;</code></example>
    public Result<IReadOnlyList<CertificateStatus>> GetAll()
    {
        var items = this.entries.Values.Select(entry =>
        {
            lock (entry.Gate) { return this.SnapshotLocked(entry); }
        }).ToArray();
        return Result<IReadOnlyList<CertificateStatus>>.Success(Array.AsReadOnly(items));
    }

    /// <inheritdoc />
    /// <example><code>var status = statuses.GetStatus("shipping");</code></example>
    public Result<CertificateStatus> GetStatus(string name)
    {
        if (!this.entries.TryGetValue(name ?? string.Empty, out var entry))
        {
            return Result<CertificateStatus>.Failure(CertificateSources.Error("UnknownCertificate"));
        }

        lock (entry.Gate) { return Result<CertificateStatus>.Success(this.SnapshotLocked(entry)); }
    }

    internal void CheckDates()
    {
        var now = this.time.GetUtcNow();
        foreach (var entry in this.entries.Values)
        {
            lock (entry.Gate) { this.ObserveValidityLocked(entry, now); }
        }

        this.metrics.PublishStatus(this);
    }

    private bool ObserveValidityLocked(Entry entry, DateTimeOffset now)
    {
        var validity = CertificateValidator.GetValidity(entry.Settings, entry.Details, now);
        if (entry.Validity == validity) { return false; }

        entry.Validity = validity;
        if (validity is CertificateValidity.Expired or CertificateValidity.NotYetValid)
        {
            this.Log(LogLevel.Error, entry.Settings, "validity", "Invalid", validity.ToString());
        }
        else if (validity is CertificateValidity.ExpiringSoon or CertificateValidity.Critical)
        {
            this.Log(LogLevel.Warning, entry.Settings, "validity", "Warning", validity.ToString());
        }

        return true;
    }

    private bool IsAvailableLocked(Entry entry) => !this.stopped.IsCancellationRequested
        && entry.Current != null && entry.CurrentFailures.Length == 0
        && entry.Validity is not CertificateValidity.NotYetValid
        && (entry.Validity != CertificateValidity.Expired || entry.Settings.purposes.Contains(CertificatePurpose.HistoricalDecryption))
        && (!entry.Settings.strict || entry.LastAttempt?.ErrorCode == null);

    private CertificateStatus SnapshotLocked(Entry entry)
    {
        var settings = entry.Settings;
        var last = entry.LastAttempt;
        var available = this.IsAvailableLocked(entry);
        var load = entry.Current != null ? CertificateLoadState.Loaded
            : entry.InFlight != null ? CertificateLoadState.Loading
            : last == null ? CertificateLoadState.NotLoaded
            : last.ErrorCode == "SecretsNotReady" ? CertificateLoadState.Deferred
            : CertificateLoadState.Failed;
        var unavailableSecret = last?.ErrorCode is "SecretUnavailable" or "SecretsNotReady";
        var invalid = entry.CurrentFailures.Length > 0 || entry.Validity == CertificateValidity.NotYetValid
            || entry.Validity == CertificateValidity.Expired && !settings.purposes.Contains(CertificatePurpose.HistoricalDecryption);
        HealthStatus? health = load switch
        {
            CertificateLoadState.NotLoaded when settings.mode == CertificateLoadingMode.OnDemand => null,
            CertificateLoadState.Deferred => null,
            CertificateLoadState.Loading or CertificateLoadState.NotLoaded => HealthStatus.Degraded,
            _ when unavailableSecret && entry.Current == null && !invalid => null,
            _ when !available && (!unavailableSecret || invalid) => settings.policy == CertificateFailurePolicy.Required
                ? HealthStatus.Unhealthy : HealthStatus.Degraded,
            _ when entry.Validity == CertificateValidity.Critical || (last?.ErrorCode != null && !unavailableSecret) => HealthStatus.Degraded,
            _ => HealthStatus.Healthy
        };
        return new CertificateStatus(
            settings.name, settings.source.Kind ?? "Unknown", settings.mode, settings.policy, load,
            entry.Validity, entry.Details, entry.Version, available, health, entry.LastLoadedAt,
            entry.LastReplacedAt, entry.LastRecoveredAt, last?.CompletedAt, entry.NextCheck, entry.LastFailureAt,
            entry.LastFailure, last?.Outcome, last?.ErrorCode,
            Array.AsReadOnly(entry.LastFailures.Union(entry.CurrentFailures).ToArray()),
            Array.AsReadOnly(entry.History.ToArray()), entry.Leases, entry.Acquisitions, settings.warning, settings.critical,
            settings.automatic, settings.strict, settings.interval, settings.timeout,
            settings.source.Kind == "Secrets" ? settings.source.Input : null,
            settings.password.Secret, Array.AsReadOnly(settings.consumers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()));
    }

    private void Log(LogLevel level, CertificateBuilder settings, string operation, string outcome, string reason)
    {
        try
        {
            this.logger.Log(level, "[Certificates] certificate state changed (name={CertificateName}, source={Source}, operation={Operation}, outcome={Outcome}, reason={Reason})",
                settings.name, settings.source.Kind ?? "Unknown", operation, outcome, reason);
        }
        catch (Exception) { /* Observability cannot change credential availability. */ }
    }
}
