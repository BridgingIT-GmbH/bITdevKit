// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Resumes bounded provider maintenance independently of enabled capture capabilities.</summary>
/// <example>Used by the shared profiling writer and its node-local health observations.</example>
public sealed class ProfilingMaintenanceService : BackgroundWorkerService
{
    private readonly IProfilingStorageProvider provider;
    private readonly IOperationProfiler profiler;
    private readonly OperationProfilingHealthState health;
    private readonly ILogger<ProfilingMaintenanceService> logger;
    private readonly ProfilingMaintenanceRequest request;
    private readonly TimeProvider clock;
    private readonly TimeSpan interval;
    private readonly TimeSpan timeout;
    private ProfilingPeriodicTimer timer;

    /// <summary>Creates a maintenance worker for use outside a host.</summary>
    /// <example><code>using var worker = new ProfilingMaintenanceService(provider, options, health);</code></example>
    public ProfilingMaintenanceService(IProfilingStorageProvider provider, ProfilingOptions options,
        OperationProfilingHealthState health, IOperationProfiler profiler = null, TimeProvider clock = null)
        : this(provider, new StandaloneLifetime(), options, health, null, profiler, clock)
    {
    }

    /// <summary>Creates a maintenance worker that observes host shutdown.</summary>
    /// <example><code>using var worker = new ProfilingMaintenanceService(provider, lifetime, options, health, logger);</code></example>
    public ProfilingMaintenanceService(IProfilingStorageProvider provider, IHostApplicationLifetime lifetime,
        ProfilingOptions options, OperationProfilingHealthState health, ILogger<ProfilingMaintenanceService> logger,
        IOperationProfiler profiler = null, TimeProvider clock = null)
        : base(new() { Schedule = BackgroundWorkerSchedule.Periodic }, lifetime, null, logger)
    {
        this.provider = provider;
        this.profiler = profiler;
        this.health = health;
        this.logger = logger;
        this.clock = clock ?? TimeProvider.System;
        this.interval = options.Storage.MaintenanceInterval;
        this.timeout = options.Operations.AttemptTimeout;
        this.request = new()
        {
            MaximumRoots = options.Storage.MaximumMaintenanceRoots, Budget = options.Storage.MaintenanceTimeBudget,
            MaximumOperationCount = provider.Capabilities.OperationRetention?.MaximumCount ?? options.Operations.MaximumRetainedOperations,
            MaximumOperationBytes = provider.Capabilities.OperationRetention is { } retention ? retention.MaximumBytes : options.Operations.MaximumRetainedBytes,
            MaximumOperationAge = provider.Capabilities.OperationRetention?.MaximumAge ?? options.Operations.MaximumOperationAge,
            MaximumRuntimeSessions = options.Runtime.MaximumRetainedSessions,
            MaximumRuntimeSessionAge = options.Runtime.MaximumSessionAge,
        };
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Resumes profiling storage clears and enforces retention limits.";

    /// <inheritdoc />
    protected override bool WaitForHostStartup => false;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "profiling-storage-maintenance";

    /// <inheritdoc />
    protected override async Task WaitForPeriodicIterationAsync(bool first, CancellationToken cancellationToken)
    {
        try
        {
            if (first)
            {
                // Keep profiling's coalesced timer on its injected clock and use the system clock for hosting.
                this.timer = new(this.interval, this.clock);
                cancellationToken.UnsafeRegister(static state => ((ProfilingMaintenanceService)state).DisposeTimer(), this);
                return;
            }

            await this.timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref this.health.Faults);
            this.DisposeTimer();
            throw;
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var boundary = this.profiler?.BeginExecutionBoundary();
            using var suppression = this.profiler?.Suppress();
            using var deadline = new CancellationTokenSource(this.timeout, this.clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);

            var result = await this.provider.ResumeMaintenanceAsync(this.request, linked.Token).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                var progress = result.Value;
                Interlocked.Add(ref this.health.RetentionRemovals, progress.RetentionRemovedOperations + progress.CapacityEvictedOperations);
                Interlocked.Exchange(ref this.health.ApplyingClears, progress.RemainingClears);
                if (progress.RemovedOperations > 0 || progress.RemovedRuntimeSessions > 0 || progress.CapacityEvictedOperations > 0)
                {
                    try
                    {
                        this.logger?.LogDebug("[Profiling] storage removals (operations={RemovedOperations}, sessions={RemovedRuntimeSessions}, evictions={CapacityEvictedOperations})",
                            progress.RemovedOperations, progress.RemovedRuntimeSessions, progress.CapacityEvictedOperations);
                    }
                    catch (Exception)
                    {
                        // A logging failure must not count as a storage failure.
                    }
                }

                return;
            }

            this.ReportIterationOutcome(result);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            this.ReportIterationOutcome(Result.Failure(new Error("Profiling storage maintenance failed.")));
        }

        Interlocked.Increment(ref this.health.Faults);
    }

    /// <summary>Releases the maintenance timer and the shared worker resources.</summary>
    /// <example><code>worker.Dispose();</code></example>
    public override void Dispose()
    {
        base.Dispose();
        this.DisposeTimer();
    }

    private void DisposeTimer()
    {
        try
        {
            this.timer?.Dispose();
        }
        catch (Exception)
        {
            Interlocked.Increment(ref this.health.Faults);
        }
    }

    private sealed class StandaloneLifetime : IHostApplicationLifetime
    {
        CancellationToken IHostApplicationLifetime.ApplicationStarted => default;
        CancellationToken IHostApplicationLifetime.ApplicationStopping => default;
        CancellationToken IHostApplicationLifetime.ApplicationStopped => default;

        void IHostApplicationLifetime.StopApplication()
        {
        }
    }
}
