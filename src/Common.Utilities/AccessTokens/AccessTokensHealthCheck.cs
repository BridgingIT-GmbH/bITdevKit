// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Aggregates observed token readiness without performing any external work.</summary>
/// <example><code>services.AddAccessTokens(tokens =&gt; tokens.WithHealthChecks());</code></example>
public sealed class AccessTokensHealthCheck(IAccessTokenStatusProvider statuses) : IHealthCheck
{
    /// <summary>Returns the worst observed severity. Idle, disabled and secret-key failures are neutral.</summary>
    /// <example><code>var readiness = await check.CheckHealthAsync(context);</code></example>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = statuses.GetAll();
        var status = snapshot.IsSuccess
            ? snapshot.Value.Min(token => token.Health) ?? HealthStatus.Healthy
            : HealthStatus.Unhealthy;
        return Task.FromResult(new HealthCheckResult(status, "Local access token readiness."));
    }
}
