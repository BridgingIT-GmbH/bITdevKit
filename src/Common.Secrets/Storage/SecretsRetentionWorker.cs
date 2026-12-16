namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Removes expired soft deletions on the host's managed store, independently of public writes.</summary>
/// <example><code>services.AddSecrets(s => s.WithLiteDb());</code></example>
public sealed class SecretsRetentionWorker(
    ILogger<SecretsRetentionWorker> logger,
    TimeProvider clock, SecretRuntime runtime, SecretTelemetry telemetry, SecretChanges changes, IHostApplicationLifetime lifetime = null)
    : BackgroundWorkerService(BackgroundWorkerServiceOptions.Periodic(Interval(runtime)), lifetime ?? IntegrationLifetime.Standalone, null, logger, clock)
{
    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Removes deleted secrets after their recovery deadline.";

    /// <inheritdoc />
    /// <example><code>protected override bool IsEnabled => true;</code></example>
    protected override bool IsEnabled => runtime.Store is ManagedSecretStore store && store.Encryption.CheckReady().IsSuccess;

    /// <inheritdoc />
    /// <example><code>protected override bool PropagateWorkerFault => false;</code></example>
    protected override bool PropagateWorkerFault => false;

    /// <summary>Waits outside the worker execution slot until initialization and seeding have completed.</summary>
    /// <example><code>await base.WaitForPeriodicIterationAsync(first, token);</code></example>
    protected override async Task WaitForPeriodicIterationAsync(bool first, CancellationToken token)
    {
        await base.WaitForPeriodicIterationAsync(first, token);
        while (SecretFailure.Code(runtime.CheckReady()) == "SecretsNotReady")
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            changes.Ready += Wake;
            try
            {
                if (SecretFailure.Code(runtime.CheckReady()) == "SecretsNotReady")
                {
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), this.TimeProvider, token);
                }
            }
            catch (TimeoutException)
            {
                logger.LogWarning("[Secrets] retention waiting for database initialization");
            }
            finally
            {
                changes.Ready -= Wake;
            }

            void Wake() => ready.TrySetResult();
        }
    }

    /// <inheritdoc />
    /// <example><code>await base.ExecuteIterationAsync(token);</code></example>
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        if (runtime.Store is not ManagedSecretStore store)
        {
            return;
        }

        var options = store.Options;
        var removed = 0;
        var versions = 0;
        var skipped = 0;
        var failed = 0;
        for (var batch = 0; batch < options.MaxBatches; batch++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = this.TimeProvider.GetTimestamp();
            // The repository creates a fresh operation scope after its own gate check.
            var result = await runtime.RunAsync(_ => store.Repository.SweepAsync(this.TimeProvider.GetUtcNow(), options.BatchSize, cancellationToken), cancellationToken);
            telemetry.RecordOperation("retention", SecretFailure.Code(result), started: started);
            if (result.IsFailure)
            {
                this.ReportIterationOutcome(result);
                logger.LogWarning("[Secrets] retention failed (reason={Reason})", SecretFailure.Code(result));
                return;
            }

            var sweep = result.Value;
            removed += sweep.RemovedNames;
            versions += sweep.RemovedVersions;
            skipped += sweep.Skipped;
            failed += sweep.Failed;
            telemetry.RecordOperation("retention_names", "removed", sweep.RemovedNames);
            telemetry.RecordOperation("retention_versions", "removed", sweep.RemovedVersions);
            telemetry.RecordOperation("retention_names", "skipped", sweep.Skipped);
            telemetry.RecordOperation("retention_names", "failed", sweep.Failed);
            logger.LogInformation("[Secrets] retention (names={RemovedNames}, versions={RemovedVersions}, skipped={Skipped}, failed={Failed})",
                sweep.RemovedNames, sweep.RemovedVersions, sweep.Skipped, sweep.Failed);
            if (sweep.RemovedNames < options.BatchSize)
            {
                break;
            }
        }

        this.ReportIterationOutcome(Result<SecretSweep>.Success(new(removed, versions, skipped, failed)), failed > 0);
    }

    private static TimeSpan Interval(SecretRuntime runtime) =>
        runtime.Store is ManagedSecretStore store && store.Encryption.CheckReady().IsSuccess
            ? store.Options.Interval
            : TimeSpan.FromMinutes(5);
}
