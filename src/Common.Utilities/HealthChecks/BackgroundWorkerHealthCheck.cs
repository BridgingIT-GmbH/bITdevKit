// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

/// <summary>Reports one health result for the background workers registered in the current host.</summary>
/// <param name="hostedServices">The host's registered services.</param>
/// <example><code>services.TryAddBackgroundWorkerHealthCheck();</code></example>
public sealed class BackgroundWorkerHealthCheck(IEnumerable<IHostedService> hostedServices) : IHealthCheck
{
    /// <summary>Reports unhealthy if any worker reports degraded or unhealthy lifecycle health.</summary>
    /// <param name="context">The health check registration context.</param>
    /// <param name="cancellationToken">The token for cancelling the check.</param>
    /// <returns>The combined lifecycle health result.</returns>
    /// <example><code>var result = await check.CheckHealthAsync(context, cancellationToken);</code></example>
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var workerCount = 0;
        var unhealthyCount = 0;
        foreach (var worker in hostedServices.OfType<BackgroundWorkerService>()
            .Distinct<BackgroundWorkerService>(ReferenceEqualityComparer.Instance))
        {
            cancellationToken.ThrowIfCancellationRequested();
            workerCount++;
            if (worker.GetStatus().Health is HealthStatus.Degraded or HealthStatus.Unhealthy)
            {
                unhealthyCount++;
            }
        }

        return Task.FromResult(unhealthyCount == 0
            ? HealthCheckResult.Healthy($"Background workers are healthy ({workerCount} registered).")
            : HealthCheckResult.Unhealthy($"{unhealthyCount} of {workerCount} background workers are not healthy."));
    }
}