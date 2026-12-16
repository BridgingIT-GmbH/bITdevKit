// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Aggregates the latest participating checks without contacting external APIs or reading credentials.</summary>
/// <example><code>services.AddHealthChecks().AddCheck&lt;ExternalApiHealthCheck&gt;("HttpClients", tags: ["ready"]);</code></example>
public sealed class ExternalApiHealthCheck(IHttpClientHealthTransport transport, IExternalApiCheck checks) : IHealthCheck
{
    /// <inheritdoc />
    /// <example><code>var result = await readiness.CheckHealthAsync(context, cancellationToken);</code></example>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var worst = HealthStatus.Healthy;
        foreach (var name in transport.Names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observation = checks.GetStatus(name);
            if (observation.IsSuccess && observation.Value.ReadinessContribution is { } contribution && contribution < worst)
            {
                worst = contribution;
            }
        }

        return Task.FromResult(new HealthCheckResult(worst, "Scheduled external API checks"));
    }
}
