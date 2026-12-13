// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Data.Common;
using System.Diagnostics;
using System.Transactions;
using Infrastructure.EntityFramework;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

/// <summary>Checks native inspection against independently queried, disposable engine fixtures.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsReaderTests</code></example>
public sealed class DatabaseMetricsReaderTests
{
    /// <summary>A late size query cannot invalidate earlier counters or spend a fresh timeout on a subsequent command.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~OpenAsync_Expired</code></example>
    [Fact]
    public async Task OpenAsync_ExpiredSizeBudget_PreservesRatesAndSuppressesEnlistment()
    {
        var clock = new FakeTimeProvider();
        var request = Request("sqlserver") with { TimeProvider = clock };
        var commands = 0;
        var enlisted = false;
        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var sut = await DatabaseMetricsReadScope.OpenAsync(request,
            _ => new SqliteConnection("Data Source=:memory:"),
            _ => "read-failed",
            async scope =>
            {
                enlisted = Transaction.Current is not null;
                await scope.ExecuteGroupAsync("rates", () => Task.FromResult(new DatabaseMetricsGroup("rates",
                    Counters: [new("file", "epoch", Reads: 1)])));
                clock.Advance(TimeSpan.FromSeconds(2));
                await scope.ExecuteGroupAsync("sizes", () => scope.ExecuteAsync("SELECT 1", (command, remaining, token) =>
                {
                    commands++;
                    remaining.ShouldBe(TimeSpan.FromSeconds(1));
                    command.CommandTimeout.ShouldBe(1);
                    clock.Advance(remaining);
                    return Task.FromResult(new DatabaseMetricsGroup("sizes"));
                }));
                await scope.ExecuteGroupAsync("log", () =>
                {
                    commands++;
                    return Task.FromResult(new DatabaseMetricsGroup("log"));
                });
            });

        enlisted.ShouldBeFalse();
        Transaction.Current.ShouldNotBeNull();
        commands.ShouldBe(1);
        sut.Groups[0].Counters.Single().Reads.ShouldBe(1);
        sut.Groups[1].Reason.ShouldBe("timeout");
        sut.Groups[2].Reason.ShouldBe("timeout");
    }

    /// <summary>Checks SQL Server file totals, cumulative I/O, engine scope, restricted access and bounded metadata contention.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReadAsync_SqlServer</code></example>
    [Fact]
    public async Task ReadAsync_SqlServer_SeparatesPermissionsAndRestoresLockTimeout()
    {
        await using var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await container.StartAsync();
        await using var admin = new SqlConnection(container.GetConnectionString());
        await admin.OpenAsync();
        await ExecuteAsync(admin, "CREATE DATABASE Sampling");
        var builder = new SqlConnectionStringBuilder(container.GetConnectionString()) { InitialCatalog = "Sampling" };
        await using var database = new SqlConnection(builder.ConnectionString);
        await database.OpenAsync();
        await ExecuteAsync(database, "CREATE TABLE dbo.MetadataProbe (Id int)");
        var request = Request("sqlserver");
        var sut = new SqlServerDatabaseMetricsReader(builder.ConnectionString);
        var before = await ScalarAsync(database, "SELECT SUM(num_of_reads) FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL)");

        var sample = await sut.ReadAsync(request);
        sample.Groups.ShouldAllBe(group => group.Reason == null);
        var fields = new DatabaseMetricsCalculator().Calculate(sample).ToDictionary(v => v.Name);
        var after = await ScalarAsync(database, "SELECT SUM(num_of_reads) FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL)");
        var counters = sample.Groups.Single(group => group.Name == "rates").Counters;
        counters.Sum(row => row.Reads).Value.ShouldBeInRange(before, after);
        fields["data_allocated_bytes"].Bytes.ShouldBe(await ScalarAsync(database, "SELECT SUM(CAST(size AS bigint)) * 8192 FROM sys.database_files WHERE type = 0"));
        fields["data_used_bytes"].Bytes.ShouldBe(await ScalarAsync(database, "SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8192 FROM sys.database_files WHERE type = 0"));
        fields["log_allocated_bytes"].Bytes.ShouldBe(await ScalarAsync(database, "SELECT SUM(CAST(size AS bigint)) * 8192 FROM sys.database_files WHERE type = 1"));
        (fields["log_used_bytes"].Bytes + fields["log_free_bytes"].Bytes).ShouldBe(await ScalarAsync(database, "SELECT total_log_size_in_bytes FROM sys.dm_db_log_space_usage"));
        fields.Keys.ShouldNotContain("cpu_cores");

        var instance = Request("sqlserver", "instance");
        await AssertCpuCapacityAsync(database, sut, instance);

        var password = "Test_9" + Guid.NewGuid().ToString("N");
        await using (var login = new SqlCommand("""
            DECLARE @ddl nvarchar(max) = 'CREATE LOGIN restricted WITH PASSWORD = ' + QUOTENAME(@password, '''');
            EXEC sys.sp_executesql @ddl;
            """, admin))
        {
            login.Parameters.AddWithValue("@password", password);
            await login.ExecuteNonQueryAsync();
        }

        await ExecuteAsync(database, "CREATE USER restricted FOR LOGIN restricted");
        builder.UserID = "restricted";
        builder.Password = password;
        var limited = new SqlServerDatabaseMetricsReader(builder.ConnectionString);
        var partial = new DatabaseMetricsCalculator().Calculate(await limited.ReadAsync(request)).ToDictionary(v => v.Name);
        partial["data_allocated_bytes"].Bytes.ShouldBe(fields["data_allocated_bytes"].Bytes);
        partial["read_bytes_per_second"].Reason.ShouldBe("permission-denied");
        partial["log_used_bytes"].Reason.ShouldBe("permission-denied");

        await ExecuteAsync(database, "BEGIN TRANSACTION; ALTER TABLE dbo.MetadataProbe ADD Data int");
        var restored = false;
        DatabaseMetricsReadScope.Observe((phase, command) =>
        {
            if (phase == "command")
            {
                // Add a metadata lookup blocked by the fixture's schema change to the real, timeout-scoped CPU batch.
                command.CommandText += " WHERE OBJECT_ID(N'dbo.MetadataProbe') IS NOT NULL";
            }
            else if (phase == "complete")
            {
                using var inspect = command.Connection.CreateCommand();
                inspect.CommandText = "SELECT @@LOCK_TIMEOUT";
                restored = Convert.ToInt32(inspect.ExecuteScalar()) == -1;
            }
        });
        try
        {
            var elapsed = Stopwatch.StartNew();
            var blocked = await sut.ReadAsync(instance);
            elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
            blocked.Groups.Single().Reason.ShouldBe("busy");
            restored.ShouldBeTrue();
        }
        finally
        {
            DatabaseMetricsReadScope.Observe(null);
            await ExecuteAsync(database, "ROLLBACK");
        }

        (await sut.ReadAsync(instance)).Groups.Single().Reason.ShouldBeNull();
    }

    /// <summary>Exercises both PostgreSQL I/O shapes, negotiated timing, missing views and independent size reads.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReadAsync_Postgres</code></example>
    [Theory]
    [InlineData(16, false)]
    [InlineData(18, true)]
    public async Task ReadAsync_Postgres_RestrictsDatabaseAndNegotiatesInstanceCounters(int version, bool timing)
    {
        await using var container = new PostgreSqlBuilder($"postgres:{version}-alpine")
            .WithDatabase("sampling").WithCommand("-c", timing ? "track_io_timing=on" : "track_io_timing=off").Build();
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await using var database = new NpgsqlConnection(connectionString);
        await database.OpenAsync();
        var request = Request("postgres");
        var sut = new PostgresDatabaseMetricsReader(connectionString);
        var queries = new List<string>();
        DatabaseMetricsReadScope.Observe((phase, command) =>
        {
            if (phase == "command")
            {
                queries.Add(command.CommandText);
            }
        });

        try
        {
            var rates = await sut.ReadAsync(request with { Sizes = false });
            var row = rates.Groups.Single();
            row.Timing.ShouldBe(timing);
            var expected = await ScalarAsync(database, "SELECT oid::bigint FROM pg_database WHERE datname=current_database()");
            row.Counters.Single().Participant.ShouldBe(expected.ToString());
            queries.Count.ShouldBe(1);
            queries[0].ShouldNotContain("pg_database_size");
            var values = new DatabaseMetricsCalculator().Calculate(rates);
            values.Single(v => v.Name == "block_read_time_ms").Reason.ShouldBe(timing ? "baseline" : "statistics-disabled");

            var size = await sut.ReadAsync(request with { Rates = false });
            var bytes = size.Groups.Single().Sizes["size_bytes"];
            bytes.ShouldBe(await ScalarAsync(database, "SELECT pg_database_size('sampling')"));
            queries.Count.ShouldBe(2);

            var instance = Request("postgres", "instance");
            var io = (await sut.ReadAsync(instance)).Groups.Single();
            io.Timing.ShouldBe(timing);
            var expectedRows = await ScalarAsync(database, """
                SELECT count(*) FROM pg_stat_io
                WHERE object IN ('relation', 'temp relation') AND (reads IS NOT NULL OR writes IS NOT NULL)
                """);
            ((long)io.Counters.Count).ShouldBe(expectedRows);
            io.Counters.Any(c => c.Reads.HasValue).ShouldBeTrue();
            if (version == 16)
            {
                io.Counters.ShouldAllBe(c => c.OperationBytes > 0);
            }
            else
            {
                io.Counters.Where(c => c.Reads.HasValue).ShouldAllBe(c => c.ReadBytes.HasValue);
            }

            queries.Count.ShouldBe(4);
            queries.Any(q => q.Contains("SET track_io_timing", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();

            // Simulate an absent catalog view without changing the server's system objects.
            var commands = 0;
            DatabaseMetricsReadScope.Observe((phase, command) =>
            {
                if (phase == "command")
                {
                    commands++;
                    command.CommandText = command.CommandText.Replace("pg_catalog.pg_stat_io", "pg_catalog.absent_io", StringComparison.Ordinal);
                }
            });
            var missing = await sut.ReadAsync(instance);
            missing.Groups.Single().Reason.ShouldBe("unsupported");
            commands.ShouldBe(1);
        }
        finally
        {
            DatabaseMetricsReadScope.Observe(null);
        }
    }

    /// <summary>Validates page arithmetic before and after freeing pages, a busy writer and recovery.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReadAsync_SqliteFile</code></example>
    [Fact]
    public async Task ReadAsync_SqliteFile_ReadsPagesWithoutCreatingOrCheckpointing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sqlite");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;
        var sut = new SqliteDatabaseMetricsReader(connectionString);
        var request = Request("sqlite") with { Rates = false };
        (await sut.ReadAsync(request)).Reason.ShouldBe("read-failed");
        File.Exists(path).ShouldBeFalse();

        try
        {
            await using var database = new SqliteConnection(connectionString);
            await database.OpenAsync();
            await ExecuteAsync(database, """
                PRAGMA auto_vacuum=NONE;
                CREATE TABLE Payload (Data blob);
                INSERT INTO Payload VALUES (zeroblob(524288));
                """);
            var before = await ComparePagesAsync();
            await ExecuteAsync(database, "DELETE FROM Payload");
            var after = await ComparePagesAsync();
            after.ShouldBeGreaterThan(before);

            await ExecuteAsync(database, "BEGIN EXCLUSIVE");
            var blocked = await sut.ReadAsync(request with { Timeout = TimeSpan.FromMilliseconds(500) });
            blocked.Groups.Single().Reason.ShouldBe("busy");
            await ExecuteAsync(database, "ROLLBACK");
            (await ComparePagesAsync()).ShouldBe(after);

            await ExecuteAsync(database, "PRAGMA journal_mode=WAL; INSERT INTO Payload VALUES (zeroblob(20000))");
            var wal = new FileInfo(path + "-wal").Length;
            await ComparePagesAsync();
            new FileInfo(path + "-wal").Length.ShouldBe(wal);

            var clock = new FakeTimeProvider();
            var phases = new List<string>();
            DatabaseMetricsReadScope.Observe((phase, command) =>
            {
                phases.Add(phase);
                if (phase == "command")
                {
                    clock.Advance(request.Timeout);
                }
            });
            var late = await sut.ReadAsync(request with { TimeProvider = clock });
            late.Groups.Single().Reason.ShouldBe("timeout");
            phases.ShouldBe(["open", "command", "complete", "disposed"]);

            async Task<long> ComparePagesAsync()
            {
                var fields = new DatabaseMetricsCalculator().Calculate(await sut.ReadAsync(request)).ToDictionary(v => v.Name);
                var pageSize = await ScalarAsync(database, "PRAGMA main.page_size");
                var total = await ScalarAsync(database, "PRAGMA main.page_count");
                var free = await ScalarAsync(database, "PRAGMA main.freelist_count");
                fields.Count.ShouldBe(3);
                fields["page_allocated_bytes"].Bytes.ShouldBe(pageSize * total);
                fields["page_free_bytes"].Bytes.ShouldBe(pageSize * free);
                fields["page_occupied_bytes"].Bytes.ShouldBe(pageSize * (total - free));
                return free;
            }
        }
        finally
        {
            DatabaseMetricsReadScope.Observe(null);
            File.Delete(path);
        }
    }

    /// <summary>Ensures unsupported SQLite resources and groups never open an independent connection.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReadAsync_SqliteUnsupported</code></example>
    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=private;Mode=Memory")]
    [InlineData("Data Source=file:scratch?mode=memory&cache=shared")]
    [InlineData("Data Source=")]
    public async Task ReadAsync_SqliteUnsupported_SkipsNativeWork(string connectionString)
    {
        var sut = new SqliteDatabaseMetricsReader(connectionString);
        var request = Request("sqlite");
        var opens = 0;
        DatabaseMetricsReadScope.Observe((phase, _) => opens += phase == "open" ? 1 : 0);
        try
        {
            (await sut.ReadAsync(request)).Reason.ShouldBe("unsupported");
            (await sut.ReadAsync(Request("sqlite", "instance"))).Reason.ShouldBe("unsupported");
            (await sut.ReadAsync(request with { Sizes = false })).Groups.ShouldBeEmpty();
            opens.ShouldBe(0);
        }
        finally
        {
            DatabaseMetricsReadScope.Observe(null);
        }
    }

    private static async Task AssertCpuCapacityAsync(SqlConnection database, SqlServerDatabaseMetricsReader sut, DatabaseMetricsReadRequest instance)
    {
        var online = await ScalarAsync(database, "SELECT COUNT(*) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE'");
        online.ShouldBeGreaterThan(0);
        var calculator = new DatabaseMetricsCalculator();
        var commands = 0;
        var hideSchedulers = false;
        DatabaseMetricsReadScope.Observe((phase, command) =>
        {
            if (phase != "command") return;
            commands++;
            if (hideSchedulers)
            {
                // Simulate unavailable scheduler metadata while leaving the process counters readable.
                command.CommandText = command.CommandText.Replace("sys.dm_os_schedulers", "sys.missing_schedulers", StringComparison.Ordinal);
            }
        });
        try
        {
            var cpu = await sut.ReadAsync(instance);
            cpu.Groups.Single().Reason.ShouldBeNull();
            cpu.Groups.Single().Counters.Single().UserMilliseconds.ShouldNotBeNull();
            cpu.Groups.Single().Counters.Single().CpuCapacityCores.ShouldBe((double)online);
            var readings = calculator.Calculate(cpu).ToDictionary(v => v.Name);
            readings.Keys.Order().ShouldBe(["cpu_cores", "cpu_time_ms", "cpu_utilization_percent"]);
            readings["cpu_utilization_percent"].State.ShouldBe("baseline");
            var next = calculator.Calculate(await sut.ReadAsync(instance));
            next.Single(v => v.Name == "cpu_utilization_percent").Value.Value.ShouldBeInRange(0d, 100d);
            commands.ShouldBe(2);

            var configured = await sut.ReadAsync(instance with { CpuCapacityCores = 0.5 });
            configured.Groups.Single().Counters.Single().CpuCapacityCores.ShouldBe(0.5);
            var capped = await sut.ReadAsync(instance with { CpuCapacityCores = online + 1 });
            capped.Groups.Single().Counters.Single().CpuCapacityCores.ShouldBe((double)online);

            hideSchedulers = true;
            var missing = calculator.Calculate(await sut.ReadAsync(instance)).ToDictionary(v => v.Name);
            missing["cpu_utilization_percent"].State.ShouldBe("unavailable");
            missing["cpu_cores"].State.ShouldBe("available");
            var fallback = await sut.ReadAsync(instance with { CpuCapacityCores = 1.5 });
            fallback.Groups.Single().Counters.Single().CpuCapacityCores.ShouldBe(1.5);
        }
        finally
        {
            DatabaseMetricsReadScope.Observe(null);
        }
    }

    private static DatabaseMetricsReadRequest Request(string provider, string scope = "database") => new(
        new("fixture", provider, scope, "", "Fixture", TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)),
        true, scope == "database", TimeSpan.FromSeconds(3), TimeProvider.System);

    private static async Task<long> ScalarAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
