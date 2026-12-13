// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using System.Data.Common;
using Application.Storage;
using Microsoft.Data.SqlClient;

/// <summary>Reads SQL Server allocation catalogs and optional bounded native page samples.</summary>
/// <example><code>var result = await reader.CaptureAsync(connection, map, descriptor, options, profile, token);</code></example>
public sealed class SqlServerStorageUsageReader
{
    /// <summary>Quotes one mapped identifier, including embedded delimiters.</summary>
    /// <example><code>var name = SqlServerStorageUsageReader.Quote("Documents");</code></example>
    public static string Quote(string value) => "[" + value.Replace("]", "]]", StringComparison.Ordinal) + "]";

    /// <summary>Builds the narrow native sample, with a sentinel row to reject truncation.</summary>
    /// <example><code>var sql = SqlServerStorageUsageReader.SampleSql(map, 0.1, 4096);</code></example>
    public static string SampleSql(StorageUsageTableMap map, double percent, int limit) => $"SELECT TOP ({checked(limit + 1)}) {Quote(map.ScopeColumn)}, {(map.OriginalColumn is null ? "CAST(0 AS BIGINT)" : Quote(map.OriginalColumn))}, {(map.StoredColumn is null ? "CAST(0 AS BIGINT)" : Quote(map.StoredColumn))} FROM {Quote(map.Items.Schema ?? "dbo")}.{Quote(map.Items.Table)} TABLESAMPLE SYSTEM ({StorageUsageReader.Number(percent)} PERCENT);";

    /// <summary>Captures independent catalog fields and retains them if sampling is unavailable.</summary>
    /// <example><code>var capture = await reader.CaptureAsync(connection, map, descriptor, options, profile, token);</code></example>
    public async Task<StorageUsageCapture> CaptureAsync(DbConnection connection, StorageUsageTableMap map, StorageUsageProviderDescriptor descriptor, StorageUsageCollectionOptions options, StorageUsageProviderProfile profile, CancellationToken token)
    {
        var started = DateTimeOffset.UtcNow;
        descriptor = descriptor with { Capabilities = descriptor.Capabilities with { SupportsSampling = false } };
        StorageUsageCapture capture = new() { Descriptor = descriptor, StartedAt = started, ReasonCode = "catalog-unavailable" };
        int? previousLockTimeout = null;
        try
        {
            await using (var settings = StorageUsageReader.Command(connection, null, "SELECT @@LOCK_TIMEOUT;", options)) previousLockTimeout = Convert.ToInt32(await settings.ExecuteScalarAsync(token));
            long? data = 0, dimensions = 0;
            double? count = null;
            long samplePages = 0;
            var sampleLayout = false;
            var objects = new HashSet<long>();
            var completed = new HashSet<StorageUsageRelation>();
            var resolved = new Dictionary<StorageUsageRelation, StorageUsageRelation>();
            var tables = map.DataTables.Concat(map.DimensionTables).ToArray();
            await using (var command = CreateCatalogCommand(connection, tables, options))
            {
                await using var result = await command.ExecuteReaderAsync(token);
                for (var index = 0; index < tables.Length; index++)
                {
                    if (index > 0 && !await result.NextResultAsync(token)) throw new InvalidOperationException("The usage catalog batch returned fewer result sets than mapped relations.");
                    var table = tables[index];
                    if (!await result.ReadAsync(token))
                    {
                        if (map.DataTables.Contains(table)) data = null; else dimensions = null;
                        continue;
                    }

                    resolved[table] = new(result.GetString(7), result.GetString(8));
                    var id = Convert.ToInt64(result.GetValue(0));
                    if (!objects.Add(id)) continue;
                    var allocation = checked(Convert.ToInt64(result.GetValue(1)) * 8192);
                    if (map.DataTables.Contains(table)) data += allocation; else dimensions += allocation;
                    if (table == map.Items)
                    {
                        count = Convert.ToDouble(result.GetValue(2));
                        samplePages = Convert.ToInt64(result.GetValue(3));
                        sampleLayout = !result.GetBoolean(4) && Convert.ToInt32(result.GetValue(5)) == 0 && Convert.ToInt32(result.GetValue(6)) == 1;
                    }

                    completed.Add(table);
                    capture = capture with
                    {
                        ItemCount = count.HasValue ? new() { Value = count, CapturedAt = DateTimeOffset.UtcNow, Quality = StorageUsageQuality.Estimated } : StorageUsageObservation.Unknown,
                        PhysicalSize = new() { DataBytes = map.DataTables.All(completed.Contains) ? data : null, DimensionsBytes = map.DimensionTables.All(completed.Contains) ? dimensions : null, CapturedAt = DateTimeOffset.UtcNow }
                    };
                }
            }

            if (resolved.Count == map.DataTables.Concat(map.DimensionTables).Distinct().Count())
            {
                map = map with { Items = resolved[map.Items], DataTables = map.DataTables.Select(table => resolved[table]).ToArray(), DimensionTables = map.DimensionTables.Select(table => resolved[table]).ToArray() };
                descriptor = descriptor with { PhysicalStoreKey = StorageUsageStoreIdentity.ResolvedKey(descriptor.DatabaseKey, descriptor.Feature, map), IsPhysicalIdentityResolved = true };
                capture = capture with { Descriptor = descriptor };
            }

            var now = DateTimeOffset.UtcNow;
            capture = capture with { ItemCount = count.HasValue ? new() { Value = count, CapturedAt = now, Quality = StorageUsageQuality.Estimated } : StorageUsageObservation.Unknown,
                PhysicalSize = new() { DataBytes = data, DimensionsBytes = dimensions, CapturedAt = now }, ReasonCode = "catalog-only" };
            if (!profile.AllowsSampling(connection.ServerVersion)) return capture with { ReasonCode = "sampling-unverified" };
            await using var isolation = StorageUsageReader.Command(connection, null, "SELECT CASE WHEN d.is_read_committed_snapshot_on = 1 AND s.transaction_isolation_level = 2 THEN 1 ELSE 0 END FROM sys.databases d CROSS JOIN sys.dm_exec_sessions s WHERE d.database_id = DB_ID() AND s.session_id = @@SPID;", options);
            if (!Convert.ToBoolean(await isolation.ExecuteScalarAsync(token))) return capture with { ReasonCode = "row-versioning-required" };
            var percent = StorageUsageReader.SamplePercent(samplePages, options);
            if (!sampleLayout || percent <= 0 || count is not > 0) return capture with { ReasonCode = "sampling-layout-unsupported" };
            capture = capture with { Descriptor = capture.Descriptor with { Capabilities = capture.Descriptor.Capabilities with { SupportsSampling = true } } };
            var sample = await StorageUsageReader.SampleAsync(connection, null, SampleSql(map, percent, options.MaxSampleRows), options, token);
            return capture with { Sample = sample.Rows, SampleComplete = sample.Complete, State = sample.Complete ? StorageUsageState.Available : StorageUsageState.Partial, ReasonCode = sample.Complete ? null : "sample-overflow" };
        }
        catch (OperationCanceledException) { return capture with { State = StorageUsageState.Stale, ReasonCode = "capture-timeout" }; }
        catch (DbException) { return capture with { Descriptor = capture.Descriptor with { Capabilities = capture.Descriptor.Capabilities with { SupportsSampling = false } }, ReasonCode = "catalog-or-sample-unavailable" }; }
        finally
        {
            if (previousLockTimeout.HasValue)
            {
                try
                {
                    await using var restore = connection.CreateCommand();
                    restore.CommandTimeout = 1;
                    restore.CommandText = $"SET LOCK_TIMEOUT {previousLockTimeout.Value};";
                    await restore.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    if (connection is SqlConnection sql) SqlConnection.ClearPool(sql);
                    await connection.CloseAsync();
                }
            }
        }
    }

    private static DbCommand CreateCatalogCommand(DbConnection connection, IReadOnlyList<StorageUsageRelation> tables, StorageUsageCollectionOptions options)
    {
        var command = StorageUsageReader.Command(connection, null, string.Empty, options);
        var sql = new StringBuilder($"SET LOCK_TIMEOUT {Math.Max(1, (int)options.LockTimeout.TotalMilliseconds)};\n");
        for (var index = 0; index < tables.Count; index++)
        {
            sql.AppendLine($"""
                SELECT t.object_id, SUM(p.used_page_count),
                       SUM(CASE WHEN p.index_id < 2 THEN p.row_count ELSE 0 END),
                       SUM(CASE WHEN p.index_id < 2 THEN p.in_row_data_page_count ELSE 0 END),
                       t.is_memory_optimized, MAX(CASE WHEN i.type NOT IN (0,1,2) THEN 1 ELSE 0 END),
                       COUNT(DISTINCT CASE WHEN p.index_id < 2 THEN p.partition_number ELSE NULL END), s.name, t.name
                FROM sys.tables t
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                JOIN sys.dm_db_partition_stats p ON p.object_id = t.object_id
                JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
                WHERE t.object_id = OBJECT_ID(CASE WHEN @schema{index} IS NULL THEN QUOTENAME(@table{index}) ELSE QUOTENAME(@schema{index}) + '.' + QUOTENAME(@table{index}) END)
                GROUP BY t.object_id, t.is_memory_optimized, s.name, t.name;
                """);
            StorageUsageReader.Parameter(command, "@schema" + index, tables[index].Schema);
            StorageUsageReader.Parameter(command, "@table" + index, tables[index].Table);
        }

        command.CommandText = sql.ToString();
        return command;
    }
}
