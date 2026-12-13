// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;

using System.Data;
using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>Implements indexed metadata and authoritative database-clock coordination.</summary>
/// <typeparam name="TContext">The host context exposing the two annotated metric entities.</typeparam>
/// <example><code>var rows = await provider.ReadStatesAsync(query, token);</code></example>
public sealed partial class EntityFrameworkMetricsStorageProvider<TContext>
{
    /// <inheritdoc />
    public MetricsStorageCapabilities Capabilities { get; } = new("database", true, true);

    /// <inheritdoc />
    public Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default) => this.ExecuteAsync(async db =>
        Result<long>.Success(await ServerNowAsync(db, cancellationToken).ConfigureAwait(false)), false, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default) => this.ExecuteAsync(async db =>
    {
        if (!MetricsStorageIdentity.IsKey(key)) return Result<MetricsStorageState>.Failure("invalid-state-key");
        var entity = await db.MetricsState.AsNoTracking().SingleOrDefaultAsync(row => row.Id == key, cancellationToken).ConfigureAwait(false);
        return Result<MetricsStorageState>.Success(entity?.ToRecord());
    }, false, cancellationToken);

    /// <inheritdoc />
    public Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default) => this.ExecuteAsync(async db =>
    {
        if (!MetricsStorageIdentity.IsValidState(next, this.policies)) return Result<bool>.Failure("invalid-state");
        var previous = await db.MetricsState.AsTracking().SingleOrDefaultAsync(row => row.Id == next.Id, cancellationToken).ConfigureAwait(false);
        if (expectedVersion is null ? previous is not null : previous?.ConcurrencyVersion != expectedVersion) return Result<bool>.Success(false);
        var entity = new MetricsStateEntity(next);
        if (previous is null) db.Add(entity);
        else db.Entry(previous).CurrentValues.SetValues(entity);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Result<bool>.Success(true);
        }
        catch (DbUpdateConcurrencyException) { return Result<bool>.Success(false); }
        catch (DbUpdateException exception) when (previous is null && IsDuplicateState(exception)) { return Result<bool>.Success(false); }
    }, true, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default) => this.ExecuteAsync(async db =>
    {
        if (!MetricsStorageIdentity.IsValidQuery(query, this.policies)) return Result<MetricsStorageStatePage>.Failure("invalid-query");
        var cursor = MetricsStorageIdentity.DecodeStateCursor(query);
        var rows = db.MetricsState.AsNoTracking().Where(row => row.Kind == query.Kind);
        if (query.NodeId is not null)
        {
            var nodeKey = MetricsStorageIdentity.Hash("node", query.NodeId);
            rows = rows.Where(row => row.NodeKey == nodeKey);
        }

        if (query.Feature is not null) rows = rows.Where(row => row.Feature == query.Feature);
        StateHeader[] candidates;
        if (cursor is null) candidates = await ReadStateHeadersAsync(rows, query.Take + 1, cancellationToken).ConfigureAwait(false);
        else
        {
            var tied = await ReadStateHeadersAsync(rows.Where(row => row.CatalogKey == cursor.CatalogKey && string.Compare(row.Id, cursor.Id) > 0), query.Take + 1, cancellationToken).ConfigureAwait(false);
            var remaining = query.Take + 1 - tied.Length;
            var later = remaining == 0 ? [] : await ReadStateHeadersAsync(rows.Where(row => string.Compare(row.CatalogKey, cursor.CatalogKey) > 0), remaining, cancellationToken).ConfigureAwait(false);
            candidates = [.. tied, .. later];
        }

        var ids = new List<string>(); long bytes = 0; var examined = 0; StateHeader last = null;
        foreach (var header in candidates.Take(query.Take))
        {
            var charge = MetricsStorageRecord.HeaderBytes + (header.MetadataBytes * 2L);
            if (header.ExpiresAt > query.Now && bytes + charge > this.policies.ReadPageBytes) break;
            last = header; examined++;
            if (header.ExpiresAt > query.Now) { ids.Add(header.Id); bytes += charge; }
        }

        var admitted = ids.Count == 0 ? [] : await db.MetricsState.AsNoTracking().Where(row => ids.Contains(row.Id) && row.MetadataExpiresAt > query.Now).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var lookup = admitted.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var result = ids.Where(lookup.ContainsKey).Select(id => lookup[id].ToRecord()).ToArray();
        var next = last is null ? null : Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new MetricsStateCursor(MetricsStorageIdentity.StateBinding(query), last.CatalogKey, last.Id)));
        return Result<MetricsStorageStatePage>.Success(new(result, next, candidates.Length > examined, examined));
    }, false, cancellationToken);

    private static Task<StateHeader[]> ReadStateHeadersAsync(IQueryable<MetricsStateEntity> rows, int take, CancellationToken token) => rows.OrderBy(row => row.CatalogKey).ThenBy(row => row.Id)
        .Select(row => new StateHeader(row.Id, row.CatalogKey, row.MetadataExpiresAt, row.MetadataBytes)).Take(take).ToArrayAsync(token);

    private static bool IsDuplicateState(DbUpdateException exception)
    {
        var error = exception.GetBaseException();
        return error is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 }
            || error is System.Data.Common.DbException { SqlState: "23505" }
            || error.GetType().GetProperty("SqliteExtendedErrorCode")?.GetValue(error) is 1555 or 2067;
    }

    private static async Task<long> ServerNowAsync(TContext db, CancellationToken token)
    {
        if (db.Database.GetDbConnection().State != ConnectionState.Open) await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandTimeout = db.Database.GetCommandTimeout() ?? 10;
        command.CommandText = db.Database.ProviderName switch
        {
            string name when name.Contains("SqlServer", StringComparison.Ordinal) => "SELECT DATEDIFF_BIG(MILLISECOND, CONVERT(datetime2, '19700101', 112), SYSUTCDATETIME())",
            string name when name.Contains("Npgsql", StringComparison.Ordinal) => "SELECT floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint",
            string name when name.Contains("Sqlite", StringComparison.Ordinal) => "SELECT CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER)",
            _ => throw new InvalidOperationException("Unsupported metrics database clock provider.")
        };

        return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed record StateHeader(string Id, string CatalogKey, long ExpiresAt, int MetadataBytes);
}
