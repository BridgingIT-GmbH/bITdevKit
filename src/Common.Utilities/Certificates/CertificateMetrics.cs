// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Records bounded aggregate measurements without retaining certificates or request identifiers.</summary>
/// <example><code>services.AddCertificates(c => c.WithMetrics());</code></example>
public sealed class CertificateMetrics
{
    private readonly IMetricsService metrics;
    private readonly Lock gate = new();

    internal CertificateMetrics(IServiceProvider services, bool enabled)
    {
        if (enabled)
        {
            try { this.metrics = services.GetService<IMetricsService>(); }
            catch (Exception) { /* Instrumentation is optional. */ }
        }
    }

    internal void RecordAttempt(string operation, string source, CertificateAttempt attempt, bool rotated, bool recovered)
    {
        if (this.metrics == null) { return; }

        try
        {
            MetricTag[] tags = [new("operation", operation), new("source", source), new("outcome", attempt.Outcome)];
            this.metrics.AddCounter(Metrics.NormalizeName("certificates_loads"), 1, tags);
            this.metrics.RecordHistogram(Metrics.NormalizeName("certificates_load_duration"), attempt.Duration.TotalMilliseconds, "ms", tags);
            if (rotated) { this.metrics.AddCounter(Metrics.NormalizeName("certificates_rotations")); }

            if (recovered) { this.metrics.AddCounter(Metrics.NormalizeName("certificates_reload_recoveries")); }
        }
        catch (Exception) { /* A faulty listener cannot change admission. */ }
    }

    internal void RecordAcquisition(string outcome)
    {
        try { this.metrics?.AddCounter(Metrics.NormalizeName("certificates_acquisitions"), 1, [new("outcome", outcome)]); }
        catch (Exception) { /* Best effort only. */ }
    }

    internal void ChangeLeases(int delta)
    {
        try { this.metrics?.AddUpDownCounter(Metrics.NormalizeName("certificates_leases_current"), delta); }
        catch (Exception) { /* Never let a listener interrupt retirement. */ }
    }

    internal void PublishStatus(ICertificateStatusProvider provider)
    {
        if (this.metrics == null) { return; }

        try
        {
            lock (this.gate)
            {
                var statuses = provider.GetAll().Value;
                this.metrics.SetGauge(Metrics.NormalizeName("certificates_registered"), statuses.Count);
                this.metrics.SetGauge(Metrics.NormalizeName("certificates_missing"), statuses.Count(x => x.ErrorCode == "CertificateMissing"));
                this.metrics.SetGauge(Metrics.NormalizeName("certificates_failed"), statuses.Count(x => x.LastOutcome == "Failed"));
                this.metrics.SetGauge(Metrics.NormalizeName("certificates_expiring"), statuses.Count(x => x.Validity == CertificateValidity.ExpiringSoon));
                this.metrics.SetGauge(Metrics.NormalizeName("certificates_critical"), statuses.Count(x => x.Validity == CertificateValidity.Critical));
                this.metrics.SetGauge(Metrics.NormalizeName("certificates_expired"), statuses.Count(x => x.Validity == CertificateValidity.Expired));
            }
        }
        catch (Exception) { /* Snapshot availability is independent of instrumentation. */ }
    }
}
