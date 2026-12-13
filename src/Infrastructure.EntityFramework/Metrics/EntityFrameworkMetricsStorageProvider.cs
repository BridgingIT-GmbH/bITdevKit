// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;

using System.Data;
using System.Transactions;
using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Stores metrics with scoped contexts, atomic fences, and indexed bounded operations.</summary>
/// <typeparam name="TContext">The host context containing the two metrics tables.</typeparam>
/// <param name="scopes">The root scope factory.</param>
/// <param name="options">The configured resource ceilings.</param>
/// <param name="timeProvider">The observation and expiration clock.</param>
/// <example><code>services.AddMetricsStorage().WithEntityFrameworkProvider&lt;LedgerDbContext&gt;();</code></example>
public sealed partial class EntityFrameworkMetricsStorageProvider<TContext>(IServiceScopeFactory scopes, MetricsStorageOptions options, TimeProvider timeProvider = null) : IMetricsStorageProvider, IMetricsStorageStateStore
    where TContext : DbContext, IMetricsDbContext
{
    private readonly MetricsStorageOptions policies = options.Freeze();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default) =>
        new MetricsStorageProtocol(this, this.policies).OpenAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default) =>
        this.ExecuteAsync(async db =>
        {
            if (!MetricsStorageIdentity.IsValidQuery(query, this.policies) || !await ActiveAsync(db, query.Generation, cancellationToken).ConfigureAwait(false)) return Result<MetricsStoragePage>.Failure("invalid-query");
            if (query.RunId is { } selectedRun && query.NodeId is not null)
            {
                var runKey = MetricsStorageIdentity.RunStateId(selectedRun);
                var nodeKey = MetricsStorageIdentity.Hash("node", query.NodeId);
                if (!await db.MetricsState.AsNoTracking().AnyAsync(row => row.Id == runKey && row.NodeKey == nodeKey, cancellationToken).ConfigureAwait(false))
                    return Result<MetricsStoragePage>.Success(new([], null, false, 0));
            }

            var binding = MetricsStorageIdentity.CheckpointBinding(query);
            var cursor = MetricsStorageIdentity.DecodeCursor(query.Cursor, binding);
            var rows = db.MetricsRecords.AsNoTracking().Where(r => r.Generation == query.Generation && r.Kind == MetricsStorageRecordKind.Checkpoint && r.SourceKey == query.SourceKey);
            var selectedOwnership = query.OwnershipKind;
            if (selectedOwnership is null && query.ResourceId is not null) selectedOwnership = MetricsOwnershipKind.SharedResource;
            if (selectedOwnership is null && (query.NodeId is not null || query.RunId is not null)) selectedOwnership = MetricsOwnershipKind.NodeRun;
            if (selectedOwnership is { } ownership) rows = rows.Where(r => r.OwnershipKind == ownership);
            if (query.NodeId is not null)
            {
                var nodeKey = MetricsStorageIdentity.Hash("node", query.NodeId);
                rows = rows.Where(r => r.NodeKey == nodeKey);
            }

            if (query.RunId is { } runId) rows = rows.Where(r => r.RunId == runId);
            if (query.ResourceId is not null) rows = rows.Where(r => r.ResourceId == query.ResourceId);
            // A canonical checkpoint identity permits exactly one checkpoint per stream.
            if (cursor is not null) rows = rows.Where(r => string.Compare(r.StreamKey, cursor.StreamKey) > 0);
            var candidates = await rows.OrderBy(r => r.StreamKey).ThenBy(r => r.Id).Select(r => new Header(r.Id, r.StreamKey, r.ObservedAt, r.ExpiresAt, r.PayloadBytes)).Take(query.Take + 1).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            return Result<MetricsStoragePage>.Success(await this.ReadPayloadsAsync(db, candidates, query.Take, query.Now, query.RemainingBytes, binding, cancellationToken).ConfigureAwait(false));
        }, false, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default) =>
        this.ExecuteAsync(async db =>
        {
            if (!ValidTake(query.Take) || !MetricsStorageIdentity.IsKey(query.StreamKey) || query.From > query.To || !await ActiveAsync(db, query.Generation, cancellationToken).ConfigureAwait(false)) return Result<MetricsStoragePage>.Failure("invalid-query");
            var binding = MetricsStorageIdentity.Binding(query.Generation, query.StreamKey, query.From, query.To);
            var cursor = MetricsStorageIdentity.DecodeCursor(query.Cursor, binding);
            var rows = db.MetricsRecords.AsNoTracking().Where(r => r.Generation == query.Generation && r.Kind == MetricsStorageRecordKind.History && r.StreamKey == query.StreamKey);
            if (query.From is { } from) rows = rows.Where(r => r.ObservedAt >= from);
            if (query.To is { } to) rows = rows.Where(r => r.ObservedAt <= to);
            Header[] candidates;
            if (cursor is null)
            {
                candidates = await ReadHeadersAsync(rows, query.Take + 1, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Separate disjoint ranges keep every engine on a compound seek, including tied timestamps.
                var tied = await ReadHeadersAsync(rows.Where(r => r.ObservedAt == cursor.ObservedAt && string.Compare(r.Id, cursor.Id) < 0), query.Take + 1, cancellationToken).ConfigureAwait(false);
                var remaining = query.Take + 1 - tied.Length;
                var earlier = remaining == 0 ? [] : await ReadHeadersAsync(rows.Where(r => r.ObservedAt < cursor.ObservedAt), remaining, cancellationToken).ConfigureAwait(false);
                candidates = [.. tied, .. earlier];
            }

            return Result<MetricsStoragePage>.Success(await this.ReadPayloadsAsync(db, candidates, query.Take, query.Now, query.RemainingBytes, binding, cancellationToken).ConfigureAwait(false));
        }, false, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default) =>
        new MetricsStorageProtocol(this, this.policies).ClearAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default) =>
        this.ExecuteAsync(async db =>
        {
            if (request.Take < 1 || request.Take > this.policies.SweepBatchSize || !await ActiveAsync(db, request.Generation, cancellationToken).ConfigureAwait(false)) return Result<MetricsStorageSweepResult>.Failure("invalid-query");
            var metadataNow = await ServerNowAsync(db, cancellationToken).ConfigureAwait(false);
            var metadataTake = Math.Max(1, request.Take / 4);
            var expiredMetadata = db.MetricsState.Where(row => row.MetadataExpiresAt <= metadataNow);
            var metadataIds = await expiredMetadata.OrderBy(row => row.MetadataExpiresAt).ThenBy(row => row.Id).Select(row => row.Id).Take(metadataTake + 1).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var selectedMetadata = metadataIds.Take(metadataTake).ToArray();
            var metadataDeleted = selectedMetadata.Length == 0 ? 0 : await expiredMetadata.Where(row => selectedMetadata.Contains(row.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            var recordTake = request.Take - metadataDeleted;
            var rows = db.MetricsRecords.Where(r => request.Retired ? r.Generation < request.Generation : r.ExpiresAt <= request.Now);
            var ids = await (request.Retired ? rows.OrderBy(r => r.Generation).ThenBy(r => r.Id) : rows.OrderBy(r => r.ExpiresAt).ThenBy(r => r.Id)).Select(r => r.Id).Take(recordTake + 1).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var selected = ids.Take(recordTake).ToArray();
            var deleted = selected.Length == 0 ? 0 : await rows.Where(r => selected.Contains(r.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            return Result<MetricsStorageSweepResult>.Success(new(deleted, ids.Length > recordTake || metadataIds.Length > metadataTake, metadataDeleted));
        }, true, cancellationToken);

    private async Task<MetricsStoragePage> ReadPayloadsAsync(TContext db, Header[] candidates, int take, long now, long remainingBytes, string binding, CancellationToken token)
    {
        var ids = new List<string>(); long bytes = 0; var examined = 0; Header last = null;
        var budgetLimited = false;
        foreach (var header in candidates.Take(take))
        {
            var charge = MetricsStorageRecord.HeaderBytes + (header.PayloadBytes * 2L);
            if (header.ExpiresAt > now && bytes + charge > this.policies.ReadPageBytes) break;
            if (header.ExpiresAt > now && bytes + charge > remainingBytes)
            {
                budgetLimited = true;
                break;
            }

            examined++; last = header;
            if (header.ExpiresAt > now) { bytes += charge; ids.Add(header.Id); }
        }

        var payloads = ids.Count == 0 ? [] : await db.MetricsRecords.AsNoTracking().Where(r => ids.Contains(r.Id) && r.ExpiresAt > now).ToArrayAsync(token).ConfigureAwait(false);
        var lookup = payloads.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var records = ids.Where(lookup.ContainsKey).Select(id => lookup[id].ToRecord()).ToArray();
        var cursor = last is null ? null : MetricsStorageIdentity.EncodeCursor(binding, new() { Id = last.Id, StreamKey = last.StreamKey, ObservedAt = last.ObservedAt });
        return new(records, cursor, candidates.Length > examined, examined) { BudgetLimited = budgetLimited };
    }

    private async Task<Result<T>> ExecuteAsync<T>(Func<TContext, Task<Result<T>>> action, bool write, CancellationToken token)
    {
        try
        {
            using var ambient = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TContext>();
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            db.Database.SetCommandTimeout(this.policies.CommandTimeout);
            var strategy = db.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = write ? await db.Database.BeginTransactionAsync(token).ConfigureAwait(false) : null;
                var result = await action(db).ConfigureAwait(false);
                if (write && result.IsSuccess) await transaction.CommitAsync(token).ConfigureAwait(false);
                return result;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException or System.Data.Common.DbException or ArgumentException)
        {
            var databaseError = exception.GetBaseException();
            var message = databaseError.Message;
            var unsupported = databaseError is System.Data.Common.DbException &&
                (message.Contains("Invalid column name", StringComparison.OrdinalIgnoreCase) || message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase)
                || message.Contains("no such column", StringComparison.OrdinalIgnoreCase) || message.Contains("no such table", StringComparison.OrdinalIgnoreCase)
                || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase));
            return Result<T>.Failure(unsupported ? "unsupported-metrics-schema" : "metrics-storage-unavailable");
        }
    }

    private static Task<Header[]> ReadHeadersAsync(IQueryable<MetricsRecordEntity> rows, int take, CancellationToken token) =>
        rows.OrderByDescending(r => r.ObservedAt).ThenByDescending(r => r.Id)
            .Select(r => new Header(r.Id, r.StreamKey, r.ObservedAt, r.ExpiresAt, r.PayloadBytes)).Take(take).ToArrayAsync(token);

    private bool ValidTake(int take) => take > 0 && take <= this.policies.ReadPageSize;
    private static Task<bool> ActiveAsync(TContext db, long generation, CancellationToken token) => db.MetricsState.AsNoTracking().AnyAsync(r => r.Id == MetricsStorageIdentity.GlobalStateId && r.Generation == generation, token);
    private sealed record Header(string Id, string StreamKey, long ObservedAt, long ExpiresAt, int PayloadBytes);

}
