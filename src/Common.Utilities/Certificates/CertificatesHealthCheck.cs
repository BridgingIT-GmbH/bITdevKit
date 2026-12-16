// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Reports aggregate local certificate readiness without issuing leases or loading sources.</summary>
/// <example><code>services.AddCertificates(c => c.WithHealthChecks());</code></example>
public sealed class CertificatesHealthCheck(ICertificateStatusProvider provider) : IHealthCheck
{
    /// <inheritdoc />
    /// <example><code>var status = await health.CheckHealthAsync(context);</code></example>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = provider.GetAll();
        if (result.IsFailure) { return Task.FromResult(HealthCheckResult.Unhealthy("Certificate registry unavailable.")); }

        var entries = result.Value;
        var health = entries.Min(x => x.Health) ?? HealthStatus.Healthy;
        var counts = new Dictionary<string, object>
        {
            ["registered"] = entries.Count,
            ["unused"] = entries.Count(x => x.LoadState == CertificateLoadState.NotLoaded && x.LoadingMode == CertificateLoadingMode.OnDemand),
            ["pending"] = entries.Count(x => x.LoadState == CertificateLoadState.Loading ||
                x.LoadState == CertificateLoadState.NotLoaded && x.LoadingMode != CertificateLoadingMode.OnDemand),
            ["deferred"] = entries.Count(x => x.LoadState == CertificateLoadState.Deferred),
            ["available"] = entries.Count(x => x.IsAvailable),
            ["missing"] = entries.Count(x => x.LastOutcome == "Missing"),
            ["failed"] = entries.Count(x => x.LastOutcome == "Failed"),
            ["unhealthy"] = entries.Count(x => x.Health == HealthStatus.Unhealthy),
            ["degraded"] = entries.Count(x => x.Health == HealthStatus.Degraded)
        };
        return Task.FromResult(new HealthCheckResult(health, "Certificate readiness", data: counts));
    }
}
