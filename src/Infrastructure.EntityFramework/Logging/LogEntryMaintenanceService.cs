// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Processes scheduled and on-demand log maintenance on one bounded worker queue.</summary>
/// <typeparam name="TContext">The logging DbContext type.</typeparam>
/// <example><code>var status = worker.GetStatus();</code></example>
public class LogEntryMaintenanceService<TContext> : BackgroundWorkerService
    where TContext : DbContext, ILoggingContext, IDisposable
{
    private readonly LogEntryMaintenanceServiceOptions options;
    private readonly LogEntryMaintenanceQueue queue;
    private readonly IServiceScopeFactory scopes;
    private readonly ILogger<LogEntryMaintenanceService<TContext>> logger;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly BackgroundWorkOperation<MaintenanceRequest, long> archive;
    private readonly BackgroundWorkOperation<MaintenanceRequest, long> delete;
    private readonly BackgroundWorkOperation<MaintenanceRequest, long> purge;

    /// <summary>Initializes a hosted log maintenance worker and binds its submission API.</summary>
    /// <example><code>var worker = new LogEntryMaintenanceService&lt;AppDbContext&gt;(logger, services, queue, lifetime, options);</code></example>
    public LogEntryMaintenanceService(ILogger<LogEntryMaintenanceService<TContext>> logger,
        IServiceProvider serviceProvider, LogEntryMaintenanceQueue queue, IHostApplicationLifetime applicationLifetime,
        LogEntryMaintenanceServiceOptions options = null)
        : base(BackgroundWorkerServiceOptions.Combined((options ??= new()).CleanupInterval, options.QueueCapacity),
            applicationLifetime, serviceProvider.GetRequiredService<IServiceScopeFactory>(), logger)
    {
        this.options = options;
        this.scopes = serviceProvider.GetRequiredService<IServiceScopeFactory>();
        this.logger = logger;
        this.archive = new("archive-log-entries", this.ExecuteMaintenanceAsync);
        this.delete = new("delete-log-entries", this.ExecuteMaintenanceAsync);
        this.purge = new("purge-log-entries", this.ExecuteMaintenanceAsync);
        this.queue = queue ?? throw new ArgumentNullException(nameof(queue));
        this.queue.Bind(this.Submit);
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Archives and deletes log entries in batches.";

    /// <inheritdoc />
    protected override bool IsEnabled => this.options.Enabled;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "scheduled-log-cleanup";

    /// <inheritdoc />
    protected override async Task WaitForPeriodicIterationAsync(bool first, CancellationToken cancellationToken)
    {
        if (first)
        {
            await this.WaitForPeriodicTickAsync(cancellationToken, waitForTick: false).ConfigureAwait(false);
            if (this.options.StartupDelay > TimeSpan.Zero)
            {
                await this.DelayAutomaticWorkAsync(this.options.StartupDelay, cancellationToken).ConfigureAwait(false);
            }

            this.ready.TrySetResult();
            await this.AdmitBufferedRequestsAsync(cancellationToken).ConfigureAwait(false);
        }

        await this.WaitForPeriodicTickAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        var now = this.TimeProvider.GetUtcNow();
        var archiveBefore = now.AddDays(-this.options.CleanupArchiveOlderThanDays);
        var deleteBefore = now.AddDays(-this.options.CleanupDeleteOlderThanDays);
        var archived = await this.ExecuteScheduledPhaseAsync(new(archiveBefore, null, this.options.CleanupBatchSize, TimeSpan.Zero),
            cancellationToken).ConfigureAwait(false);
        var deleted = await this.ExecuteScheduledPhaseAsync(new(null, deleteBefore, this.options.CleanupBatchSize, TimeSpan.Zero),
            cancellationToken).ConfigureAwait(false);

        if (archived.IsFailure && deleted.IsFailure)
        {
            this.ReportIterationOutcome(Result<long>.Failure(new Error("Both scheduled log maintenance phases failed.")));
            return;
        }

        this.ReportIterationOutcome(Result<long>.Success(archived.Value + deleted.Value), partial: archived.IsFailure || deleted.IsFailure);
    }

    private async Task AdmitBufferedRequestsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && this.queue.TryDequeue(out var request))
        {
            var operation = request.Archive ? this.archive : this.delete;
            var result = await this.EnqueueAsync(operation, new(
                request.Archive ? request.OlderThan : null,
                request.Archive ? null : request.OlderThan,
                Math.Max(1, request.BatchSize), request.DelayInterval), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                return;
            }
        }
    }

    private Result<BackgroundWorkReceipt<long>> Submit(DateTimeOffset? archiveBefore, DateTimeOffset? deleteBefore, int batchSize, TimeSpan delay)
    {
        var operation = archiveBefore.HasValue
            ? deleteBefore.HasValue ? this.purge : this.archive
            : this.delete;
        return this.Enqueue(operation, new(archiveBefore, deleteBefore, batchSize, delay));
    }

    private async Task<Result<long>> ExecuteMaintenanceAsync(IServiceProvider services, MaintenanceRequest request, CancellationToken cancellationToken)
    {
        await this.ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var context = services.GetRequiredService<TContext>();
        var affected = 0L;
        if (request.ArchiveBefore is { } archiveBefore)
        {
            affected += await ArchiveAsync(context, archiveBefore, request.BatchSize, request.Delay, cancellationToken).ConfigureAwait(false);
        }

        if (request.DeleteBefore is { } deleteBefore)
        {
            affected += await DeleteAsync(context, deleteBefore, request.BatchSize, request.Delay, cancellationToken).ConfigureAwait(false);
        }

        return Result<long>.Success(affected);
    }

    private async Task<Result<long>> ExecuteScheduledPhaseAsync(MaintenanceRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using var scope = this.scopes.CreateAsyncScope();
            return await this.ExecuteMaintenanceAsync(scope.ServiceProvider, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            this.logger.LogError(exception, "[{LogKey}] scheduled log maintenance phase failed (archiveBefore={ArchiveBefore}, deleteBefore={DeleteBefore})",
                "LOG", request.ArchiveBefore, request.DeleteBefore);
            return Result<long>.Failure(new Error("Scheduled log maintenance phase failed."));
        }
    }

    private sealed record MaintenanceRequest(DateTimeOffset? ArchiveBefore, DateTimeOffset? DeleteBefore, int BatchSize, TimeSpan Delay);

    private static async Task<long> ArchiveAsync(
        TContext context,
        DateTimeOffset olderThan,
        int batchSize,
        TimeSpan delayInterval,
        CancellationToken cancellationToken)
    {
        var affected = 0L;
        while (true)
        {
            var updatedCount = await context.LogEntries
                .Where(e => e.TimeStamp <= olderThan && (e.IsArchived == null || e.IsArchived == false))
                .OrderBy(e => e.Id)
                .Take(batchSize)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsArchived, true), cancellationToken);

            if (updatedCount == 0)
            {
                return affected;
            }

            affected += updatedCount;

            if (delayInterval > TimeSpan.Zero)
            {
                await Task.Delay(delayInterval, cancellationToken);
            }
        }
    }

    private static async Task<long> DeleteAsync(
        TContext context,
        DateTimeOffset olderThan,
        int batchSize,
        TimeSpan delayInterval,
        CancellationToken cancellationToken)
    {
        var affected = 0L;
        while (true)
        {
            var deletedCount = await context.LogEntries
                .Where(e => e.TimeStamp <= olderThan && e.IsArchived == true)
                .OrderBy(e => e.Id)
                .Take(batchSize)
                .ExecuteDeleteAsync(cancellationToken);

            if (deletedCount == 0)
            {
                return affected;
            }

            affected += deletedCount;

            if (delayInterval > TimeSpan.Zero)
            {
                await Task.Delay(delayInterval, cancellationToken);
            }
        }
    }
}
