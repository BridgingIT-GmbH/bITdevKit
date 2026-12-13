// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Data.Common;
using System.Globalization;
using BridgingIT.DevKit.Common;
using Npgsql;

/// <summary>Reads PostgreSQL database statistics or the instance relation I/O view without changing statistics settings.</summary>
/// <example><code>var reader = new PostgresDatabaseMetricsReader(connectionString);</code></example>
public sealed class PostgresDatabaseMetricsReader(string connectionString) : IDatabaseMetricsReader
{
    private const string Database = """
        SELECT datid::bigint, blks_read, blks_hit, blk_read_time, blk_write_time,
               pg_catalog.current_setting('track_io_timing') = 'on',
               pg_catalog.current_setting('track_counts') = 'on',
               pg_catalog.pg_postmaster_start_time(), stats_reset, pg_catalog.pg_is_in_recovery()
        FROM pg_catalog.pg_stat_database WHERE datname = pg_catalog.current_database()
        """;

    private const string Size = "SELECT pg_catalog.pg_database_size(pg_catalog.current_database())";

    private const string Capabilities = """
        SELECT pg_catalog.current_setting('server_version_num')::integer,
               pg_catalog.current_setting('track_io_timing') = 'on',
               count(*) FILTER (WHERE attname IN ('read_bytes', 'write_bytes')) = 2,
               count(*) FILTER (WHERE attname = 'op_bytes') = 1
        FROM pg_catalog.pg_attribute
        WHERE attrelid = pg_catalog.to_regclass('pg_catalog.pg_stat_io') AND NOT attisdropped
        """;

    private const string IoColumns = """
        SELECT backend_type, object, context, reads, writes, read_time, write_time,
               pg_catalog.pg_postmaster_start_time(), stats_reset, pg_catalog.pg_is_in_recovery(),
        """;

    private const string IoRows = """
         FROM pg_catalog.pg_stat_io
         WHERE object IN ('relation', 'temp relation') AND (reads IS NOT NULL OR writes IS NOT NULL)
        """;

    private const string LegacyIo = IoColumns + " op_bytes " + IoRows;

    private const string NativeIo = IoColumns + """
         CASE WHEN read_bytes BETWEEN 0 AND 9223372036854775807 THEN read_bytes::bigint END,
         CASE WHEN write_bytes BETWEEN 0 AND 9223372036854775807 THEN write_bytes::bigint END
        """ + IoRows;

    /// <summary>Normalizes a single endpoint and preserves the exact database name. Multiple hosts or an implicit database require an alias.</summary>
    /// <example><code>var key = PostgresDatabaseMetricsReader.ResolveIdentity(connectionString);</code></example>
    public static (string Instance, string Database) ResolveIdentity(string connectionString)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            var database = string.IsNullOrWhiteSpace(builder.Database) ? null : MetricsStorageIdentity.Hash(builder.Database);
            var host = builder.Host?.Trim();
            if (string.IsNullOrEmpty(host) || host.Contains(','))
            {
                return (null, database);
            }

            var port = builder.Port;
            if (!host.StartsWith('/') && !host.StartsWith('@'))
            {
                var colon = host.LastIndexOf(':');
                if (colon >= 0 && (host.IndexOf(':') == colon || host.LastIndexOf(']') == colon - 1))
                {
                    if (!int.TryParse(host[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port))
                    {
                        return (null, database);
                    }

                    host = host[..colon];
                }

                host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
            }

            return (host.Length == 0 || port is < 1 or > 65535
                ? null : MetricsStorageIdentity.Hash(host, port.ToString(CultureInfo.InvariantCulture)), database);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException or NotSupportedException)
        {
            return default;
        }
    }

    /// <summary>Checks instance capabilities before reading the matching I/O columns. Database size runs only when due.</summary>
    /// <example><code>var sample = await reader.ReadAsync(request, token);</code></example>
    public Task<DatabaseMetricsReadResult> ReadAsync(DatabaseMetricsReadRequest request, CancellationToken cancellationToken = default)
    {
        var instance = request.Descriptor.Scope == "instance";
        if (!request.Rates && (instance || !request.Sizes))
        {
            return Task.FromResult(new DatabaseMetricsReadResult(request, []));
        }

        return DatabaseMetricsReadScope.OpenAsync(request,
            seconds => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
            {
                Enlist = false,
                Timeout = seconds,
                CancellationTimeout = 150,
                IncludeErrorDetail = false,
                SearchPath = "pg_catalog"
            }.ConnectionString),
            Classify,
            async scope =>
            {
                if (request.Rates)
                {
                    await scope.ExecuteGroupAsync("rates", () => instance ? ReadInstanceAsync(scope) : ReadDatabaseAsync(scope)).ConfigureAwait(false);
                }

                if (!instance && request.Sizes)
                {
                    await scope.ExecuteGroupAsync("sizes", async () =>
                    {
                        var rows = await scope.QueryAsync(Size, row => Number(row, 0), Configure, true).ConfigureAwait(false);
                        return new("sizes", Sizes: new Dictionary<string, long?> { ["size_bytes"] = rows.Single() });
                    }).ConfigureAwait(false);
                }
            }, cancellationToken);
    }

    private static async Task<DatabaseMetricsGroup> ReadDatabaseAsync(DatabaseMetricsReadScope scope)
    {
        var rows = await scope.QueryAsync(Database, row =>
        {
            if (!row.GetBoolean(6))
            {
                return new DatabaseMetricsGroup("rates", Reason: "statistics-disabled");
            }

            var counter = new DatabaseMetricsCounter(row.GetInt64(0).ToString(CultureInfo.InvariantCulture), Epoch(row),
                Reads: Number(row, 1), BufferHits: Number(row, 2),
                ReadMilliseconds: Milliseconds(row, 3), WriteMilliseconds: Milliseconds(row, 4));
            return new DatabaseMetricsGroup("rates", Counters: [counter], Timing: row.GetBoolean(5));
        }, Configure, true).ConfigureAwait(false);
        return rows.Single();
    }

    private static async Task<DatabaseMetricsGroup> ReadInstanceAsync(DatabaseMetricsReadScope scope)
    {
        var capabilities = await scope.QueryAsync(Capabilities, row =>
            (Version: row.GetInt32(0), Timing: row.GetBoolean(1), Native: row.GetBoolean(2), Fixed: row.GetBoolean(3)), Configure, true).ConfigureAwait(false);
        var shape = capabilities.Single();
        if (shape.Version < 160000 || !(shape.Native || shape.Fixed))
        {
            return new("rates", Reason: "unsupported");
        }

        var rows = await scope.QueryAsync(shape.Native ? NativeIo : LegacyIo, row => new DatabaseMetricsCounter(
            MetricsStorageIdentity.Hash(row.GetString(0), row.GetString(1), row.GetString(2)), Epoch(row),
            Reads: Number(row, 3), Writes: Number(row, 4),
            ReadBytes: shape.Native ? Number(row, 10) : null,
            WriteBytes: shape.Native ? Number(row, 11) : null,
            ReadMilliseconds: Milliseconds(row, 5), WriteMilliseconds: Milliseconds(row, 6),
            OperationBytes: shape.Native ? null : Number(row, 10)), Configure, true).ConfigureAwait(false);
        return new("rates", Counters: rows, Timing: shape.Timing);
    }

    private static string Epoch(DbDataReader row) => MetricsStorageIdentity.Hash(
        row.GetDateTime(7).Ticks.ToString(CultureInfo.InvariantCulture),
        row.IsDBNull(8) ? null : row.GetDateTime(8).Ticks.ToString(CultureInfo.InvariantCulture),
        row.GetBoolean(9) ? "replica" : "primary");

    private static long? Number(DbDataReader row, int column) => row.IsDBNull(column) ? null : row.GetInt64(column);

    private static decimal? Milliseconds(DbDataReader row, int column) => row.IsDBNull(column) ? null : (decimal)row.GetDouble(column);

    private static void Configure(DbCommand command, TimeSpan remaining)
    {
        // Npgsql executes this batch in one implicit transaction. The local settings end with this command, even after an error.
        var milliseconds = (int)Math.Clamp(remaining.TotalMilliseconds, 1, int.MaxValue);
        command.CommandText = """
            SELECT pg_catalog.set_config('lock_timeout', @lock_wait, true),
                   pg_catalog.set_config('statement_timeout', @budget, true);

            """ + command.CommandText;
        var parameters = ((NpgsqlCommand)command).Parameters;
        parameters.AddWithValue("lock_wait", Math.Min(150, milliseconds).ToString(CultureInfo.InvariantCulture));
        parameters.AddWithValue("budget", milliseconds.ToString(CultureInfo.InvariantCulture));
    }

    private static string Classify(Exception exception) => exception switch
    {
        PostgresException { SqlState: "42501" or "28000" or "28P01" } => "permission-denied",
        PostgresException { SqlState: "55P03" or "40P01" } => "busy",
        PostgresException { SqlState: "57014" } => "timeout",
        PostgresException { SqlState: "42P01" or "42703" or "42883" } => "unsupported",
        _ => "read-failed"
    };
}
