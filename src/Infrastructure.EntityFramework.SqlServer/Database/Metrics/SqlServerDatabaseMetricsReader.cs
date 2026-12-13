// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Data;
using System.Data.Common;
using System.Globalization;
using BridgingIT.DevKit.Common;
using Microsoft.Data.SqlClient;

/// <summary>Reads SQL Server database files or instance CPU with independent inspection permissions.</summary>
/// <example><code>var reader = new SqlServerDatabaseMetricsReader(connectionString);</code></example>
public sealed class SqlServerDatabaseMetricsReader(string connectionString) : IDatabaseMetricsReader
{
    private const string CpuCounters = """
        SELECT process_user_time_ms, process_kernel_time_ms, sqlserver_start_time,
               HASHBYTES('SHA2_256', CONVERT(nvarchar(128), SERVERPROPERTY('ComputerNamePhysicalNetBIOS')))
        """;

    private const string Cpu = CpuCounters + """
        , (SELECT COUNT(*) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE')
        FROM sys.dm_os_sys_info
        """;

    private const string Files = """
        SELECT CONVERT(int, v.file_id), f.file_guid, v.num_of_reads, v.num_of_writes, v.num_of_bytes_read,
               v.num_of_bytes_written, v.io_stall_read_ms, v.io_stall_write_ms, s.sqlserver_start_time,
               HASHBYTES('SHA2_256', CONVERT(nvarchar(128), SERVERPROPERTY('ComputerNamePhysicalNetBIOS')))
        FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL) AS v
        LEFT JOIN sys.database_files AS f ON v.file_id = f.file_id
        CROSS JOIN sys.dm_os_sys_info AS s
        """;

    private const string Allocation = """
        SELECT type, CONVERT(bigint, size),
               CASE WHEN type = 0 THEN CONVERT(bigint, FILEPROPERTY(name, 'SpaceUsed')) END
        FROM sys.database_files WHERE type IN (0, 1)
        """;

    private const string Log = """
        SELECT total_log_size_in_bytes, used_log_space_in_bytes FROM sys.dm_db_log_space_usage
        """;

    /// <summary>Normalizes protocol, endpoint and catalog without connecting. Returns opaque components, or null for ambiguous targets.</summary>
    /// <example><code>var key = SqlServerDatabaseMetricsReader.ResolveIdentity(connectionString);</code></example>
    public static (string Instance, string Database) ResolveIdentity(string connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            var catalog = string.IsNullOrWhiteSpace(builder.InitialCatalog) || !string.IsNullOrEmpty(builder.AttachDBFilename)
                ? null : MetricsStorageIdentity.Hash(builder.InitialCatalog);
            var endpoint = builder.DataSource.Trim().ToLowerInvariant();
            if (endpoint.StartsWith("tcp:", StringComparison.Ordinal))
            {
                endpoint = endpoint[4..].Trim();
            }

            var parts = endpoint.Split(',', StringSplitOptions.TrimEntries);
            var names = parts[0].Split('\\', StringSplitOptions.TrimEntries);
            var host = names[0] is "." or "(local)" ? "localhost" : names[0].TrimEnd('.');
            var port = names.Length == 1 ? 1433 : 0;
            if (host.Length == 0 || host.StartsWith("np:", StringComparison.Ordinal) || host.StartsWith("lpc:", StringComparison.Ordinal)
                || parts.Length > 2 || names.Length > 2 || (names.Length == 2 && names[1].Length == 0)
                || (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)))
            {
                return (null, catalog);
            }

            return (MetricsStorageIdentity.Hash("tcp", host, names.ElementAtOrDefault(1), port.ToString(CultureInfo.InvariantCulture)), catalog);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException or NotSupportedException)
        {
            return default;
        }
    }

    /// <summary>Collects the requested scope. DMV denial does not discard file allocations visible to the user.</summary>
    /// <example><code>var sample = await reader.ReadAsync(request, token);</code></example>
    public Task<DatabaseMetricsReadResult> ReadAsync(DatabaseMetricsReadRequest request, CancellationToken cancellationToken = default)
    {
        var instance = request.Descriptor.Scope == "instance";
        if (!request.Rates && (instance || !request.Sizes))
        {
            return Task.FromResult(new DatabaseMetricsReadResult(request, []));
        }

        return DatabaseMetricsReadScope.OpenAsync(request,
            seconds => new SqlConnection(new SqlConnectionStringBuilder(connectionString)
            {
                ConnectTimeout = seconds,
                ConnectRetryCount = 0,
                Enlist = false
            }.ConnectionString),
            Classify,
            async scope =>
            {
                if (request.Rates)
                {
                    await scope.ExecuteGroupAsync("rates", () => instance
                        ? ReadCpuAsync(scope, request.CpuCapacityCores)
                        : ReadFilesAsync(scope)).ConfigureAwait(false);
                }

                if (!instance && request.Sizes)
                {
                    await scope.ExecuteGroupAsync("sizes", () => ReadAllocationAsync(scope)).ConfigureAwait(false);
                    await scope.ExecuteGroupAsync("log", () => ReadLogAsync(scope)).ConfigureAwait(false);
                }
            }, cancellationToken);
    }

    private static async Task<DatabaseMetricsGroup> ReadCpuAsync(DatabaseMetricsReadScope scope, double? limit)
    {
        var budget = limit is > 0 && double.IsFinite(limit.Value) ? limit : null;
        DatabaseMetricsCounter ReadCounter(DbDataReader row, int online) =>
            new("engine", Epoch(row, 2), UserMilliseconds: row.GetInt64(0), KernelMilliseconds: row.GetInt64(1))
            {
                // A container quota can be lower than the number of online SQL Server schedulers.
                CpuCapacityCores = online > 0 ? Math.Min(budget ?? online, online) : budget
            };

        try
        {
            var counters = await scope.QueryAsync(Cpu, row => ReadCounter(row, row.GetInt32(4)), Configure).ConfigureAwait(false);
            return new("rates", Counters: counters);
        }
        catch (SqlException exception) when (Classify(exception) is "unsupported" or "permission-denied")
        {
            // A restricted login may still be able to read process CPU without scheduler metadata.
            var counters = await scope.QueryAsync(CpuCounters + " FROM sys.dm_os_sys_info", row => ReadCounter(row, 0), Configure).ConfigureAwait(false);
            return new("rates", Counters: counters);
        }
    }

    private static async Task<DatabaseMetricsGroup> ReadFilesAsync(DatabaseMetricsReadScope scope)
    {
        var counters = await scope.QueryAsync(Files, row =>
            new DatabaseMetricsCounter($"{row.GetInt32(0)}-{row.GetValue(1)}", Epoch(row, 8),
                row.GetInt64(2), row.GetInt64(3), row.GetInt64(4), row.GetInt64(5), row.GetInt64(6), row.GetInt64(7)), Configure).ConfigureAwait(false);
        return new("rates", Counters: counters);
    }

    private static string Epoch(DbDataReader row, int column) => MetricsStorageIdentity.Hash(
        row.GetDateTime(column).Ticks.ToString(CultureInfo.InvariantCulture),
        row.IsDBNull(column + 1) ? null : Convert.ToHexString((byte[])row.GetValue(column + 1)));

    private static async Task<DatabaseMetricsGroup> ReadAllocationAsync(DatabaseMetricsReadScope scope)
    {
        var files = await scope.QueryAsync(Allocation, row => (
            IsData: row.GetByte(0) == 0,
            Allocated: checked(row.GetInt64(1) * 8192),
            Used: row.IsDBNull(2) ? (long?)null : checked(row.GetInt64(2) * 8192)), Configure).ConfigureAwait(false);
        var data = files.Where(f => f.IsData).ToList();
        var allocated = data.Count > 0 ? data.Sum(f => f.Allocated) : (long?)null;
        var used = data.Count > 0 && data.All(f => f.Used >= 0 && f.Used <= f.Allocated) ? data.Sum(f => f.Used) : null;
        return new("sizes", Sizes: new Dictionary<string, long?>
        {
            ["data_allocated_bytes"] = allocated,
            ["data_used_bytes"] = used,
            ["data_free_bytes"] = allocated - used,
            ["log_allocated_bytes"] = files.Any(f => !f.IsData) ? files.Where(f => !f.IsData).Sum(f => f.Allocated) : null
        });
    }

    private static async Task<DatabaseMetricsGroup> ReadLogAsync(DatabaseMetricsReadScope scope)
    {
        var rows = await scope.QueryAsync(Log, row => (Total: row.GetInt64(0), Used: row.GetInt64(1)), Configure).ConfigureAwait(false);
        var log = rows.Single();
        if (log.Used < 0 || log.Used > log.Total)
        {
            return new("log", Reason: "read-failed");
        }

        return new("log", Sizes: new Dictionary<string, long?>
        {
            ["log_used_bytes"] = log.Used,
            ["log_free_bytes"] = log.Total - log.Used
        });
    }

    private static void Configure(DbCommand command, TimeSpan remaining)
    {
        // LOCK_TIMEOUT requires a literal. The nested batch restores the caller's setting on exit, including errors.
        var prefix = remaining.TotalMilliseconds >= 150 ? "SET LOCK_TIMEOUT 150; " : "SET LOCK_TIMEOUT 0; ";
        var statement = prefix + command.CommandText;
        command.CommandText = "EXEC sys.sp_executesql @statement";
        ((SqlCommand)command).Parameters.Add("@statement", SqlDbType.NVarChar, -1).Value = statement;
    }

    private static string Classify(Exception exception) => exception switch
    {
        SqlException { Number: 229 or 262 or 297 or 300 or 916 or 18456 } => "permission-denied",
        SqlException { Number: 1205 or 1222 } => "busy",
        SqlException { Number: -2 } => "timeout",
        SqlException { Number: 207 or 208 or 195 } => "unsupported",
        _ => "read-failed"
    };
}
