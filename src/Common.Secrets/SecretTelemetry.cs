namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Records bounded operational metrics and metadata-only local audit events.</summary>
/// <example><code>services.AddSecrets(s => s.WithInMemory());</code></example>
public sealed class SecretTelemetry(IServiceProvider services, ILogger<SecretTelemetry> logger, TimeProvider clock, IMetricsService metrics = null)
{
    internal void RecordOperation(string operation, IResult result) => this.RecordOperation(operation, SecretFailure.Code(result));

    internal void RecordOperation(string operation, string outcome, long count = 1, long? started = null)
    {
        if (metrics == null)
        {
            return;
        }

        var provider = services.GetRequiredService<SecretRuntime>().Kind switch
        {
            "Configuration" => "configuration",
            "Environment" => "environment",
            "Files" => "files",
            "InMemory" => "memory",
            "Factory" => "factory",
            "EntityFramework" => "ef",
            "LiteDb" => "litedb",
            "AzureKeyVault" => "azure",
            _ => "custom"
        };

        try
        {
            ReadOnlySpan<MetricTag> tags = [new("provider", provider), new("operation", operation), new("outcome", outcome)];
            metrics.AddCounter("bdk_secrets_operations", count, tags);
            if (started.HasValue)
            {
                metrics.RecordHistogram("bdk_secrets_duration", clock.GetElapsedTime(started.Value).TotalMilliseconds, "ms", tags);
            }
        }
        catch (Exception)
        {
            // A failing optional metrics sink cannot change credential or commit outcomes.
        }
    }

    internal long Start() => clock.GetTimestamp();

    internal void Audit(string operation, string name, string version, IResult result, long? started = null)
    {
        this.RecordOperation(operation, SecretFailure.Code(result), started: started);
        logger.Log(result.IsSuccess ? LogLevel.Information : LogLevel.Warning,
            "[Secrets] {Operation} at {Timestamp} by {Actor} (name={SecretName}, version={Version}, outcome={Outcome}, correlation={CorrelationId})",
            operation, clock.GetUtcNow(), Thread.CurrentPrincipal?.Identity?.Name ?? "application", name, version,
            SecretFailure.Code(result), Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"));
    }
}
