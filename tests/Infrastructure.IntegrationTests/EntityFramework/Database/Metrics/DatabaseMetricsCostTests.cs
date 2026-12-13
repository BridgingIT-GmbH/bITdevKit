// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using BridgingIT.DevKit.Tests.Metrics;
using Infrastructure.EntityFramework;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

/// <summary>Compares native command counts, plans and timings across identical schemas with different row counts.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsCostTests</code></example>
public sealed class DatabaseMetricsCostTests
{
    /// <summary>Compares real scheduled and requested SQLite reads with zero and one hundred health dashboard polls.</summary>
    /// <example><code>await tests.ReadHealthAsync_PollingDoesNotMeasureOrRenew();</code></example>
    [Fact]
    public async Task ReadHealthAsync_PollingDoesNotMeasureOrRenew()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sqlite");
        var target = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;
        try
        {
            await using (var database = new SqliteConnection(target))
            {
                await database.OpenAsync();
                await ExecuteAsync(database, "CREATE TABLE Inventory (Id INTEGER PRIMARY KEY)");
            }

            var baseline = await MeasureAsync(0);
            var polled = await MeasureAsync(100);

            polled.Opens.ShouldBe(2);
            polled.Commands.ShouldBeGreaterThan(0);
            polled.Writes.ShouldBeGreaterThan(0);
            polled.Batches.ShouldBe(2);
            polled.ShouldBe(baseline);
        }
        finally
        {
            DatabaseMetricsReadScope.Observe(null);
            File.Delete(path);
        }

        async Task<(int Opens, int Commands, int Writes, int Batches)> MeasureAsync(int polls)
        {
            var clock = new MetricsTestTimeProvider();
            var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
            DatabaseMetricsRegistration.Register(services, "sqlite", "database", new(),
                () => ("host", "inventory"), () => new SqliteDatabaseMetricsReader(target));
            services.AddSingleton(sp => Substitute.ForTypeForwardingTo<IMetricsStorageProvider, InMemoryMetricsStorageProvider>(
                sp.GetRequiredService<MetricsStorageOptions>(), clock));
            await using var host = services.BuildServiceProvider();
            var provider = host.GetRequiredService<IMetricsStorageProvider>();
            var worker = host.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
            var resource = worker.GetResources().Single();
            var leases = host.GetRequiredService<MetricsResourceCoordinator>();
            var writer = host.GetRequiredService<MetricsStorageCoordinator>();
            var sut = host.GetRequiredService<IMetricsHealthQueryService>();
            var trace = new Trace();
            DatabaseMetricsReadScope.Observe(trace.Record);
            for (var cycle = 0; cycle < 2; cycle++)
            {
                if (cycle == 1)
                {
                    (await leases.RequestCollectionAsync(DatabaseMetricCatalog.Feature, [resource])).IsSuccess.ShouldBeTrue();
                    clock.Advance(TimeSpan.FromSeconds(10));
                }

                await leases.RenewAsync();
                await worker.CollectAsync(resource);
                await writer.CaptureAsync();
                await writer.FlushAsync();
                var before = provider.ReceivedCalls().Count();
                for (var poll = 0; poll < polls / 2; poll++)
                {
                    var result = await sut.ReadAsync(new(AllNodes: true));
                    result.IsSuccess.ShouldBeTrue();
                    result.Value.Owners.Count(entry => entry.ResourceId == resource).ShouldBe(1);
                }

                var calls = provider.ReceivedCalls().Skip(before).Select(call => call.GetMethodInfo().Name).ToArray();
                var reads = calls.Where(name => name != "get_Capabilities").ToArray();
                reads.Length.ShouldBe(polls == 0 ? 0 : 5);
                reads.ShouldAllBe(name => name == "ReadStateAsync" || name == "ReadStatesAsync" || name == "GetUtcNowAsync");
            }

            var names = provider.ReceivedCalls().Select(call => call.GetMethodInfo().Name).ToArray();
            return (trace.Opens, trace.Commands.Count, names.Count(name => name is "OpenAsync" or "CompareExchangeStateAsync"),
                names.Count(name => name == "WriteBatchAsync"));
        }
    }

    /// <summary>Captures only synthetic fixture shapes and timing data. Seeding and plan inspection run outside the timed interval.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReadAsync_MillionRows</code></example>
    [Fact]
    public async Task ReadAsync_MillionRows_HasBoundedIndependentCommandCounts()
    {
        var proof = new List<object>();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "bITdevKit.slnx")))
        {
            root = root.Parent;
        }

        root.ShouldNotBeNull();
        var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "artifacts", "database-metrics", "verification"));
        var file = Path.Combine(directory.FullName, "cost.json");
        var options = new JsonSerializerOptions { WriteIndented = true };

        foreach (var engine in new[] { "sqlite", "postgres16", "postgres18", "sqlserver" })
        {
            var sqlitePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sqlite");
            try
            {
                await using var sql = engine == "sqlserver" ? new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build() : null;
                await using var postgres = engine.StartsWith("postgres", StringComparison.Ordinal)
                    ? new PostgreSqlBuilder($"postgres:{engine[^2..]}-alpine").WithDatabase("cost").Build() : null;
                if (sql is not null)
                {
                    await sql.StartAsync();
                    await using var master = new SqlConnection(sql.GetConnectionString());
                    await master.OpenAsync();
                    await ExecuteAsync(master, "CREATE DATABASE CostFixture");
                }

                if (postgres is not null)
                {
                    await postgres.StartAsync();
                }

                await using DbConnection database = sql is not null
                    ? new SqlConnection(new SqlConnectionStringBuilder(sql.GetConnectionString()) { InitialCatalog = "CostFixture" }.ConnectionString)
                    : postgres is not null ? new NpgsqlConnection(postgres.GetConnectionString())
                    : new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sqlitePath, Pooling = false }.ConnectionString);
                var provider = postgres is null ? engine : "postgres";
                IDatabaseMetricsReader sut = provider switch
                {
                    "sqlserver" => new SqlServerDatabaseMetricsReader(database.ConnectionString),
                    "postgres" => new PostgresDatabaseMetricsReader(database.ConnectionString),
                    _ => new SqliteDatabaseMetricsReader(database.ConnectionString)
                };
                await database.OpenAsync();
                await ExecuteAsync(database, """
                    CREATE TABLE SyntheticPayload (Id int NOT NULL PRIMARY KEY, Bucket int NOT NULL);
                    CREATE INDEX SyntheticBucket ON SyntheticPayload(Bucket);
                    """);
                var counts = new Dictionary<(string Scope, bool Rates, bool Sizes), int>();
                foreach (var rows in new[] { 0, 1_000_000 })
                {
                    if (rows > 0)
                    {
                        await ExecuteAsync(database, provider switch
                        {
                            "sqlserver" => "INSERT INTO SyntheticPayload SELECT value, value % 991 FROM GENERATE_SERIES(1, 1000000)",
                            "postgres" => "INSERT INTO SyntheticPayload SELECT id, id % 991 FROM generate_series(1, 1000000) AS id",
                            _ => """
                                WITH RECURSIVE seq(id) AS (SELECT 1 UNION ALL SELECT id + 1 FROM seq WHERE id < 1000000)
                                INSERT INTO SyntheticPayload SELECT id, id % 991 FROM seq
                                """
                        });
                    }

                    (await ScalarAsync(database, "SELECT COUNT(*) FROM SyntheticPayload")).ShouldBe(rows);
                    var files = postgres is null ? (long?)null : await ScalarAsync(database, """
                        SELECT count(*) FROM pg_catalog.pg_ls_dir('base/' ||
                            (SELECT oid::text FROM pg_catalog.pg_database WHERE datname=pg_catalog.current_database()))
                        """);
                    var commands = new HashSet<string>();
                    foreach (var scope in provider == "sqlite" ? new[] { "database" } : ["database", "instance"])
                    {
                        var rates = provider != "sqlite";
                        var sizes = scope == "database";
                        var descriptor = new DatabaseMetricsDescriptor("test", provider, scope, "", "Fixture", TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
                        var request = new DatabaseMetricsReadRequest(descriptor, rates, sizes, TimeSpan.FromSeconds(3), TimeProvider.System);
                        var calculator = new DatabaseMetricsCalculator();
                        for (var index = 0; index <= 6; index++)
                        {
                            if (!rates && index is >= 1 and <= 3)
                            {
                                continue;
                            }

                            var attempt = request with { Sizes = sizes && (index == 0 || index > 3) };
                            var trace = new Trace();
                            DatabaseMetricsReadScope.Observe(trace.Record);
                            var watch = Stopwatch.StartNew();
                            var sample = await sut.ReadAsync(attempt);
                            watch.Stop();
                            DatabaseMetricsReadScope.Observe(null);
                            var values = calculator.Calculate(sample);
                            proof.Add(new
                            {
                                engine,
                                version = database.ServerVersion,
                                rows,
                                files,
                                scope,
                                mode = index == 0 ? "warm-up" : index <= 3 ? "rates" : "full",
                                elapsedMs = watch.Elapsed.TotalMilliseconds,
                                opens = trace.Opens,
                                peakConnections = trace.Peak,
                                commandCount = trace.Commands.Count,
                                statements = trace.Statements,
                                lockWaitLimitMs = provider == "sqlite" ? 0 : 150,
                                lockConflict = sample.Groups.Any(g => g.Reason == "busy"),
                                groups = sample.Groups.Select(g => new { g.Name, g.Reason, g.Timing }),
                                sample.Reason,
                                fields = values.Select(v => new { v.Name, v.State, v.Reason })
                            });
                            trace.Opens.ShouldBe(1);
                            trace.Peak.ShouldBe(1);
                            trace.Active.ShouldBe(0);
                            sample.Reason.ShouldBeNull();
                            sample.Groups.ShouldNotBeEmpty();
                            sample.Groups.ShouldAllBe(g => g.Reason == null);
                            var key = (scope, rates, attempt.Sizes);
                            counts.TryAdd(key, trace.Commands.Count);
                            trace.Commands.Count.ShouldBe(counts[key]);
                            trace.Commands.Count.ShouldBeInRange(1, 5);
                            commands.UnionWith(trace.Commands);
                        }
                    }

                    foreach (var command in commands)
                    {
                        command.ShouldNotContain("Synthetic", Case.Insensitive);
                        await CheckPlanAsync(database, command);
                    }

                    proof.Add(new { engine, rows, plansChecked = commands.Count, applicationTableOrIndexReads = 0 });
                    proof.Add(await ProbeLockAsync(database, sut, engine, provider, rows));
                }
            }
            finally
            {
                DatabaseMetricsReadScope.Observe(null);
                File.Delete(sqlitePath);
                await File.WriteAllTextAsync(file, JsonSerializer.Serialize(proof, options));
            }
        }
    }

    private static async Task<object> ProbeLockAsync(DbConnection database, IDatabaseMetricsReader sut, string engine, string provider, int rows)
    {
        var sqlite = provider == "sqlite";
        var descriptor = new DatabaseMetricsDescriptor("test", provider, sqlite ? "database" : "instance",
            "", "Fixture", TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
        var request = new DatabaseMetricsReadRequest(descriptor, !sqlite, sqlite, TimeSpan.FromSeconds(3), TimeProvider.System);
        await ExecuteAsync(database, provider switch
        {
            "sqlserver" => "BEGIN TRANSACTION; ALTER TABLE SyntheticPayload ADD Probe int",
            "postgres" => "BEGIN; LOCK TABLE pg_catalog.pg_stat_io IN ACCESS EXCLUSIVE MODE",
            _ => "BEGIN EXCLUSIVE"
        });
        var trace = new Trace();
        DatabaseMetricsReadScope.Observe((phase, command) =>
        {
            trace.Record(phase, command);
            if (phase == "command" && provider == "sqlserver")
            {
                // Add a metadata-only lookup to the CPU query while the fixture holds the schema lock.
                command.CommandText += " WHERE OBJECT_ID(N'dbo.SyntheticPayload') IS NOT NULL";
            }
        });
        try
        {
            var elapsed = Stopwatch.StartNew();
            var sample = await sut.ReadAsync(request);
            elapsed.Stop();
            var group = sample.Groups.Single();
            group.Reason.ShouldBe("busy");
            elapsed.Elapsed.ShouldBeLessThan(request.Timeout);
            trace.Peak.ShouldBe(1);
            trace.Active.ShouldBe(0);
            return new
            {
                engine,
                rows,
                mode = "contention",
                group.Reason,
                elapsedMs = elapsed.Elapsed.TotalMilliseconds,
                commandCount = trace.Commands.Count,
                statements = trace.Statements
            };
        }
        finally
        {
            DatabaseMetricsReadScope.Observe(null);
            await ExecuteAsync(database, "ROLLBACK");
        }
    }

    private static async Task CheckPlanAsync(DbConnection database, string sql)
    {
        if (database is SqlConnection)
        {
            await ExecuteAsync(database, "SET SHOWPLAN_XML ON");
        }

        try
        {
            await using var command = database.CreateCommand();
            command.CommandText = database switch
            {
                NpgsqlConnection => "EXPLAIN (FORMAT JSON) " + sql,
                SqliteConnection => "EXPLAIN " + sql,
                _ => sql
            };
            await using var reader = await command.ExecuteReaderAsync();
            var plans = 0;
            while (await reader.ReadAsync())
            {
                plans++;
                if (database is SqliteConnection)
                {
                    reader.GetString(1).ShouldNotBe("OpenRead");
                }
                else
                {
                    reader.GetString(0).ShouldNotContain("Synthetic", Case.Insensitive);
                }
            }

            plans.ShouldBeGreaterThan(0);
        }
        finally
        {
            if (database is SqlConnection)
            {
                await ExecuteAsync(database, "SET SHOWPLAN_XML OFF");
            }
        }
    }

    private static async Task ExecuteAsync(DbConnection database, string sql)
    {
        await using var command = database.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(DbConnection database, string sql)
    {
        await using var command = database.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private sealed class Trace
    {
        private long started;

        public readonly List<string> Commands = [];

        public readonly List<object> Statements = [];

        public int Opens;

        public int Peak;

        public int Active;

        /// <summary>Records command shapes and connection lifetime only inside this fixture's execution context.</summary>
        /// <example><code>DatabaseMetricsReadScope.Observe(trace.Record);</code></example>
        public void Record(string phase, DbCommand command)
        {
            switch (phase)
            {
                case "open":
                    this.Opens++;
                    this.Peak = Math.Max(this.Peak, ++this.Active);
                    break;
                case "disposed":
                    this.Active--;
                    break;
                case "command":
                    this.Commands.Add(command.CommandText);
                    this.started = Stopwatch.GetTimestamp();
                    break;
                case "complete":
                    var text = this.Commands[^1];
                    var shape = new[]
                    {
                        "dm_os_sys_info", "dm_io_virtual_file_stats", "database_files", "dm_db_log_space_usage",
                        "pg_stat_database", "pg_database_size", "pg_attribute", "pg_stat_io", "page_count", "page_size",
                        "freelist_count", "BEGIN DEFERRED", "ROLLBACK"
                    }.Where(text.Contains).ToArray();
                    this.Statements.Add(new { shape, elapsedMs = Stopwatch.GetElapsedTime(this.started).TotalMilliseconds });
                    break;
            }
        }
    }
}
