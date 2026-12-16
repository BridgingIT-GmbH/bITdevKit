namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

/// <summary>Reports a bounded provider-level availability probe, never checking any individual secret.</summary>
/// <example><code>var report = await checks.CheckHealthAsync(r => r.Name == "Secrets");</code></example>
public sealed class SecretsHealthCheck(ISecretProvider provider, SecretRuntime runtime, SecretStatusProvider status,
    SecretTelemetry telemetry, ILogger<SecretsHealthCheck> logger, TimeProvider clock) : IHealthCheck
{
    /// <inheritdoc />
    /// <example><code>var result = await check.CheckHealthAsync(context, token);</code></example>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        string outcome;
        try
        {
            outcome = SecretFailure.Code(await provider.CheckHealthAsync(timeout.Token).WaitAsync(timeout.Token));
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            outcome = timeout.IsCancellationRequested ? "Timeout" : "SecretUnavailable";
        }

        var result = outcome switch
        {
            "Success" => HealthCheckResult.Healthy(),
            "SecretUnsupported" => HealthCheckResult.Degraded(outcome),
            _ => HealthCheckResult.Unhealthy(outcome)
        };
        var current = result.Status.ToString();
        var previous = status.RecordHealth(current, result.Description);
        telemetry.RecordOperation("health", outcome);
        if (previous != current)
        {
            logger.Log(result.Status == HealthStatus.Healthy ? LogLevel.Information : LogLevel.Warning,
                "[Secrets] provider {Provider} changed from {Previous} to {Current} (reason={Reason})", runtime.Kind, previous, current, outcome);
        }

        return result;
    }
}
