// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Data.Common;
using BridgingIT.DevKit.Common;
using Microsoft.Data.Sqlite;
using SQLitePCL;

/// <summary>Reads main database pages from an existing SQLite file. SQLite has no independent engine counters.</summary>
/// <example><code>var reader = new SqliteDatabaseMetricsReader(connectionString);</code></example>
public sealed class SqliteDatabaseMetricsReader(string connectionString) : IDatabaseMetricsReader
{
    /// <summary>Returns opaque physical host and absolute file identities. Memory and temporary databases have no file identity.</summary>
    /// <example><code>var key = SqliteDatabaseMetricsReader.ResolveIdentity(connectionString);</code></example>
    public static (string Instance, string Database) ResolveIdentity(string connectionString)
    {
        var host = MetricsStorageIdentity.Hash(Environment.MachineName.Trim().ToLowerInvariant());
        var path = FilePath(connectionString);
        return (host, path is null ? null : MetricsStorageIdentity.Hash(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path));
    }

    /// <summary>Runs synchronous native work off the scheduler and retains the task until disposal, including after cancellation.</summary>
    /// <example><code>var sample = await reader.ReadAsync(request, token);</code></example>
    public Task<DatabaseMetricsReadResult> ReadAsync(DatabaseMetricsReadRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.Sizes || request.Descriptor.Scope != "database")
        {
            return Task.FromResult(DatabaseMetricsReadResult.Failed(request, "unsupported"));
        }

        var started = request.TimeProvider.GetTimestamp();
        return Task.Run(async () =>
        {
            var path = FilePath(connectionString);
            if (path is null || !File.Exists(path))
            {
                return DatabaseMetricsReadResult.Failed(request, path is null ? "unsupported" : "read-failed");
            }

            var remaining = request.Timeout - request.TimeProvider.GetElapsedTime(started);
            return await this.ReadFileAsync(request with { Timeout = remaining }, path, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static string FilePath(string connectionString)
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            var file = builder.DataSource;
            if (builder.Mode == SqliteOpenMode.Memory || string.IsNullOrWhiteSpace(file))
            {
                return null;
            }

            if (file.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = file[5..].Split('?', 2);
                if (parts.Length == 2 && parts[1].Contains("mode=memory", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                file = Uri.UnescapeDataString(parts[0]);
                if (file.StartsWith("//", StringComparison.Ordinal))
                {
                    if (!Uri.TryCreate("file:" + file, UriKind.Absolute, out var uri) || !uri.IsLoopback)
                    {
                        return null;
                    }

                    file = uri.LocalPath;
                }
            }

            if (string.IsNullOrWhiteSpace(file) || file.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (file.StartsWith("|DataDirectory|", StringComparison.OrdinalIgnoreCase))
            {
                var directory = AppDomain.CurrentDomain.GetData("DataDirectory") as string ?? AppContext.BaseDirectory;
                file = Path.Combine(directory, file[15..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }

            return Path.GetFullPath(file);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or FormatException or NotSupportedException)
        {
            return null;
        }
    }

    private Task<DatabaseMetricsReadResult> ReadFileAsync(DatabaseMetricsReadRequest request, string path, CancellationToken token) =>
        DatabaseMetricsReadScope.OpenAsync(request,
            _ => new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                Cache = SqliteCacheMode.Private,
                Password = new SqliteConnectionStringBuilder(connectionString).Password,
                DefaultTimeout = 1
            }.ConnectionString),
            Classify,
            scope => scope.ExecuteGroupAsync("sizes", () => ReadPagesAsync(scope)), token);

    private static async Task<DatabaseMetricsGroup> ReadPagesAsync(DatabaseMetricsReadScope scope)
    {
        // One deferred read transaction keeps the three header observations consistent under concurrent writes.
        await scope.ExecuteAsync("BEGIN DEFERRED", StepAsync).ConfigureAwait(false);
        var pageSize = await scope.ExecuteAsync("PRAGMA main.page_size", StepAsync).ConfigureAwait(false);
        var total = await scope.ExecuteAsync("PRAGMA main.page_count", StepAsync).ConfigureAwait(false);
        var free = await scope.ExecuteAsync("PRAGMA main.freelist_count", StepAsync).ConfigureAwait(false);
        await scope.ExecuteAsync("ROLLBACK", StepAsync).ConfigureAwait(false);
        if (pageSize <= 0 || total < 0 || free < 0 || free > total)
        {
            return new("sizes", Reason: "read-failed");
        }

        return new("sizes", Sizes: new Dictionary<string, long?>
        {
            ["page_allocated_bytes"] = checked(pageSize * total),
            ["page_free_bytes"] = checked(pageSize * free),
            ["page_occupied_bytes"] = checked(pageSize * (total - free))
        });
    }

    private static Task<long> StepAsync(DbCommand command, TimeSpan remaining, CancellationToken token)
    {
        // Microsoft.Data.Sqlite retries busy steps for at least one second. Step the owned handle once instead.
        var db = ((SqliteConnection)command.Connection).Handle;
        token.ThrowIfCancellationRequested();
        var result = raw.sqlite3_prepare_v2(db, command.CommandText, out var statement);
        using (statement)
        {
            SqliteException.ThrowExceptionForRC(result, db);
            token.ThrowIfCancellationRequested();
            result = raw.sqlite3_step(statement);
            SqliteException.ThrowExceptionForRC(result, db);
            if (result != raw.SQLITE_ROW && command.CommandText.StartsWith("PRAGMA", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Missing page metadata.");
            }

            return Task.FromResult(result == raw.SQLITE_ROW ? raw.sqlite3_column_int64(statement, 0) : 0L);
        }
    }

    private static string Classify(Exception exception) => exception switch
    {
        SqliteException { SqliteErrorCode: 5 or 6 } => "busy",
        SqliteException { SqliteErrorCode: 3 or 23 } => "permission-denied",
        _ => "read-failed"
    };
}
