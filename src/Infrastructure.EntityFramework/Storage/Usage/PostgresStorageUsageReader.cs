// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using System.Data.Common;
using Application.Storage;

/// <summary>Reads PostgreSQL relation catalogs and short read-only SYSTEM samples.</summary>
/// <example><code>var capture = await reader.CaptureAsync(connection, map, descriptor, options, profile, token);</code></example>
public sealed class PostgresStorageUsageReader
{
    /// <summary>Quotes one trusted mapped identifier.</summary>
    /// <example><code>var quoted = PostgresStorageUsageReader.Quote("Documents");</code></example>
    public static string Quote(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>Builds a metadata-only native page sample with an overflow sentinel.</summary>
    /// <example><code>var sql = PostgresStorageUsageReader.SampleSql(map, 0.1, 4096);</code></example>
    public static string SampleSql(StorageUsageTableMap map, double percent, int limit) => $"SELECT {Quote(map.ScopeColumn)}, {(map.OriginalColumn is null ? "CAST(0 AS BIGINT)" : Quote(map.OriginalColumn))}, {(map.StoredColumn is null ? "CAST(0 AS BIGINT)" : Quote(map.StoredColumn))} FROM {Quote(map.Items.Schema ?? "public")}.{Quote(map.Items.Table)} TABLESAMPLE SYSTEM ({StorageUsageReader.Number(percent)}) LIMIT {checked(limit + 1)};";

    /// <summary>Includes each leaf relation's indexes and TOAST once, preserving partial catalogs.</summary>
    /// <example><code>var capture = await reader.CaptureAsync(connection, map, descriptor, options, profile, token);</code></example>
    public async Task<StorageUsageCapture> CaptureAsync(DbConnection connection, StorageUsageTableMap map, StorageUsageProviderDescriptor descriptor, StorageUsageCollectionOptions options, StorageUsageProviderProfile profile, CancellationToken token)
    {
        var started = DateTimeOffset.UtcNow;
        descriptor = descriptor with { Capabilities = descriptor.Capabilities with { SupportsSampling = false } };
        StorageUsageCapture capture = new() { Descriptor = descriptor, StartedAt = started, ReasonCode = "catalog-unavailable" };
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, token);
        try
        {
            await using (var settings = StorageUsageReader.Command(connection, transaction, $"SET TRANSACTION READ ONLY; SET LOCAL lock_timeout = '{Math.Max(1, (int)options.LockTimeout.TotalMilliseconds)}ms'; SET LOCAL statement_timeout = '{Math.Max(1, (int)options.CollectionTimeout.TotalMilliseconds)}ms';", options)) await settings.ExecuteNonQueryAsync(token);
            long? data = 0, dimensions = 0;
            double? count = null;
            long samplePages = 0;
            var sampleLayout = false;
            var objects = new HashSet<long>();
            var completed = new HashSet<StorageUsageRelation>();
            var resolved = new Dictionary<StorageUsageRelation, StorageUsageRelation>();
            foreach (var table in map.DataTables.Concat(map.DimensionTables))
            {
                await using var command = StorageUsageReader.Command(connection, transaction, """
                    WITH RECURSIVE relations AS (
                        SELECT c.oid, c.relkind, c.reltuples, c.relpages, n.nspname, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                        WHERE c.oid = to_regclass(CASE WHEN @schema IS NULL THEN quote_ident(@table) ELSE quote_ident(@schema) || '.' || quote_ident(@table) END)
                        UNION ALL
                        SELECT c.oid, c.relkind, c.reltuples, c.relpages, n.nspname, c.relname FROM relations r JOIN pg_inherits i ON i.inhparent = r.oid JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                    )
                    SELECT oid::bigint, relkind::text, reltuples::double precision,
                           CASE WHEN relkind = 'r' THEN pg_relation_size(oid) / current_setting('block_size')::bigint ELSE 0::bigint END,
                           CASE WHEN relkind = 'p' THEN 0::bigint ELSE pg_total_relation_size(oid) END, nspname, relname
                    FROM relations;
                    """, options);
                StorageUsageReader.Parameter(command, "@schema", table.Schema);
                StorageUsageReader.Parameter(command, "@table", table.Table);
                await using var result = await command.ExecuteReaderAsync(token);
                var found = false;
                double? rowCount = 0;
                long pages = 0;
                var ordinary = true;
                var relationCount = 0;
                while (await result.ReadAsync(token))
                {
                    found = true;
                    relationCount++;
                    if (relationCount == 1) resolved[table] = new(result.GetString(5), result.GetString(6));
                    if (!objects.Add(result.GetInt64(0))) continue;
                    var kind = result.GetString(1);
                    ordinary &= kind == "r";
                    if (kind == "p") continue;

                    if (kind != "r") { rowCount = null; continue; }

                    var rows = result.GetDouble(2);
                    rowCount = rows < 0 ? null : rowCount + rows;
                    pages += result.GetInt64(3);
                    var allocation = result.GetInt64(4);
                    if (map.DataTables.Contains(table)) data += allocation; else dimensions += allocation;
                }

                if (!found) { if (map.DataTables.Contains(table)) data = null; else dimensions = null; }

                if (table == map.Items) { count = found ? rowCount : null; samplePages = pages; sampleLayout = ordinary && relationCount == 1; }

                completed.Add(table);
                capture = capture with
                {
                    ItemCount = count.HasValue ? new() { Value = count, CapturedAt = DateTimeOffset.UtcNow, Quality = StorageUsageQuality.Estimated } : StorageUsageObservation.Unknown,
                    PhysicalSize = new() { DataBytes = map.DataTables.All(completed.Contains) ? data : null, DimensionsBytes = map.DimensionTables.All(completed.Contains) ? dimensions : null, CapturedAt = DateTimeOffset.UtcNow }
                };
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
            var percent = StorageUsageReader.SamplePercent(samplePages, options);
            if (!sampleLayout || percent <= 0 || count is not > 0) return capture with { ReasonCode = "sampling-layout-unsupported" };
            capture = capture with { Descriptor = capture.Descriptor with { Capabilities = capture.Descriptor.Capabilities with { SupportsSampling = true } } };
            var sample = await StorageUsageReader.SampleAsync(connection, transaction, SampleSql(map, percent, options.MaxSampleRows), options, token);
            return capture with { Sample = sample.Rows, SampleComplete = sample.Complete, State = sample.Complete ? StorageUsageState.Available : StorageUsageState.Partial, ReasonCode = sample.Complete ? null : "sample-overflow" };
        }
        catch (OperationCanceledException) { return capture with { State = StorageUsageState.Stale, ReasonCode = "capture-timeout" }; }
        catch (DbException) { return capture with { Descriptor = capture.Descriptor with { Capabilities = capture.Descriptor.Capabilities with { SupportsSampling = false } }, ReasonCode = "catalog-or-sample-unavailable" }; }
        finally { await transaction.RollbackAsync(CancellationToken.None); }
    }
}
