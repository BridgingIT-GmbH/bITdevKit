// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Xml.Linq;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Owns isolated qualification resources and captures the actual production query plans.</summary>
/// <example><code>await using var host = await MetricsStorageScaleHost.CreateAsync(target, connection);</code></example>
public sealed partial class MetricsStorageScaleHost : IAsyncDisposable
{
    private readonly DirectoryInfo directory = CreateResourceDirectory();
    private readonly MetricsStoragePlanCaptureInterceptor capture = new();
    private ServiceProvider services;
    private LiteDbFeatureOptions nativeOptions;
    private string target;

    /// <summary>Gets the deterministic observation clock.</summary>
    /// <example><code>var now = host.Clock.GetUtcNow();</code></example>
    public MetricsTestTimeProvider Clock { get; } = new();

    /// <summary>Gets the actual selected storage provider.</summary>
    /// <example><code>await host.Provider.OpenAsync(new(runId));</code></example>
    public IMetricsStorageProvider Provider { get; private set; }

    /// <summary>Creates a disposable catalog or native file and its real store implementation.</summary>
    /// <example><code>await using var host = await MetricsStorageScaleHost.CreateAsync("sqlite");</code></example>
    public static async Task<MetricsStorageScaleHost> CreateAsync(string target, string connection = null)
    {
        var host = new MetricsStorageScaleHost { target = target };

        var registrations = new ServiceCollection();
        registrations.AddSingleton<TimeProvider>(host.Clock);
        if (target == "litedb")
        {
            global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
            registrations.AddLiteDbDatabase(options => options.ConnectionString = Path.Combine(host.directory.FullName, "metrics.db"));
            registrations.AddMetricsStorage().WithLiteDbProvider(options => host.nativeOptions = options);
        }
        else
        {
            var catalog = "metrics_scale_" + Guid.NewGuid().ToString("N");
            var selectedConnection = target switch
            {
                "postgres" => new Npgsql.NpgsqlConnectionStringBuilder(connection) { Database = catalog }.ConnectionString,
                "sqlserver" => new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection) { InitialCatalog = catalog }.ConnectionString,
                _ => "Data Source=" + Path.Combine(host.directory.FullName, "metrics.db")
            };

            registrations.AddDbContext<MetricsDbContext>(options =>
            {
                options.AddInterceptors(host.capture);
                switch (target)
                {
                    case "sqlite": options.UseSqlite(selectedConnection); break;
                    case "postgres": options.UseNpgsql(selectedConnection); break;
                    case "sqlserver": options.UseSqlServer(selectedConnection); break;
                    default: throw new ArgumentOutOfRangeException(nameof(target));
                }
            });
            registrations.AddMetricsStorage().WithEntityFrameworkProvider<MetricsDbContext>();
        }

        host.services = registrations.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        host.Provider = host.services.GetRequiredService<IMetricsStorageProvider>();
        if (target != "litedb")
        {
            await using var scope = host.services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<MetricsDbContext>().Database.EnsureCreatedAsync();
        }

        return host;
    }

    /// <summary>Inspects exact latest, cursor, missing, source, expiry, and retired index paths.</summary>
    /// <example><code>var plans = await host.InspectAsync(state, stream, token);</code></example>
    public async Task<object> InspectAsync(MetricsStorageState state, string stream, CancellationToken token)
    {
        if (this.target == "litedb") return await this.InspectNativeAsync(state, stream, token);
        this.capture.Start();
        var now = this.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        var latest = await this.Provider.ReadHistoryAsync(new(state.Generation, stream, now, 32), token);
        if (latest.Value.HasMore) await this.Provider.ReadHistoryAsync(new(state.Generation, stream, now, 32, latest.Value.Cursor), token);
        await this.Provider.ReadHistoryAsync(new(state.Generation, MetricsStorageIdentity.Hash("missing-plan"), now, 32), token);
        var checkpoints = await this.Provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, 32), token);
        if (checkpoints.Value.HasMore) await this.Provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, 32, checkpoints.Value.Cursor), token);
        await this.Provider.SweepAsync(new(state.Generation, this.Clock.GetUtcNow().AddDays(-100).ToUnixTimeMilliseconds(), 32, false), token);
        await this.Provider.SweepAsync(new(state.Generation, now, 32, true), token);
        await this.Provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, 32, OwnershipKind: MetricsOwnershipKind.NodeRun, NodeId: state.NodeId), token);
        await this.Provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, 32, OwnershipKind: MetricsOwnershipKind.NodeRun, NodeId: state.NodeId, RunId: state.WriterRunId), token);
        await this.Provider.ReadCheckpointsAsync(new(state.Generation, "qualification", now, 32, OwnershipKind: MetricsOwnershipKind.SharedResource), token);
        var commands = this.capture.Stop();
        commands.Count.ShouldBeGreaterThanOrEqualTo(5);
        await using var scope = this.services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsDbContext>();
        await db.Database.OpenConnectionAsync(token);
        var connection = db.Database.GetDbConnection();
        var results = new List<object>();
        foreach (var query in commands)
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 60;
            command.CommandText = this.target switch
            {
                "sqlite" => "EXPLAIN QUERY PLAN " + query.Sql,
                "postgres" => "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + query.Sql,
                _ => "SET STATISTICS XML ON; " + query.Sql + "; SET STATISTICS XML OFF;"
            };

            foreach (var value in query.Parameters)
            {
                var parameter = command.CreateParameter(); parameter.ParameterName = value.Name; parameter.DbType = value.Type; parameter.Value = value.Value;
                command.Parameters.Add(parameter);
            }

            var plans = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                do
                {
                    while (await reader.ReadAsync(token))
                    {
                        if (this.target == "sqlite") plans.Add(reader.GetString(3));
                        else if (reader.FieldCount == 1 && !reader.IsDBNull(0))
                        {
                            var value = reader.GetValue(0);
                            var plan = value is System.Data.SqlTypes.SqlXml xmlValue ? xmlValue.Value : value.ToString();
                            if (this.target == "postgres" || plan.Contains("<ShowPlanXML", StringComparison.Ordinal)) plans.Add(plan);
                        }
                    }
                } while (await reader.NextResultAsync(token));
            }

            var raw = string.Join("\n", plans);
            raw.ShouldNotBeNullOrWhiteSpace();
            var evidenceDirectory = Path.Combine(FindRepositoryRoot(), "artifacts", "metrics-storage", "node-specific", "plans", this.target);
            Directory.CreateDirectory(evidenceDirectory);
            await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, results.Count.ToString("D2") + ".json"), JsonSerializer.Serialize(new { query.Sql, Plan = raw }), token);
            if (this.target == "sqlite")
            {
                raw.ShouldContain("SEARCH"); raw.ShouldNotContain("SCAN __Metrics_Records"); raw.ShouldNotContain("USE TEMP B-TREE");
            }
            else if (this.target == "postgres")
            {
                using var json = JsonDocument.Parse(raw);
                raw.ShouldNotContain("Seq Scan"); raw.ShouldNotContain("\"Node Type\": \"Sort\"");
                AssertPostgresCandidates(json.RootElement[0].GetProperty("Plan"));
            }
            else
            {
                var xml = XDocument.Parse(raw);
                var operators = xml.Descendants().Where(element => element.Name.LocalName == "RelOp").ToArray();
                operators.Any(element => element.Attribute("PhysicalOp")?.Value is "Table Scan" or "Clustered Index Scan" or "Sort").ShouldBeFalse();
                foreach (var counters in operators.Where(element => element.Descendants().Any(child => child.Name.LocalName == "Object" && child.Attribute("Index")?.Value.Contains("Generation_Kind", StringComparison.Ordinal) == true))
                    .SelectMany(element => element.Descendants().Where(child => child.Name.LocalName == "RunTimeCountersPerThread")))
                {
                    var reads = (double?)counters.Attribute("ActualRowsRead");
                    if (reads.HasValue) reads.Value.ShouldBeLessThanOrEqualTo(33);
                }

                command.CommandText = "SET STATISTICS XML OFF";
                await command.ExecuteNonQueryAsync(token);
            }

            results.Add(new { Sql = query.Sql, Plan = raw });
        }

        var bulkPlans = this.target == "sqlserver" ? await InspectSqlServerBulkPlansAsync(connection, token) : [];
        return new { Engine = this.target, EngineVersion = connection.ServerVersion, SchemaTables = 2, Statistics = this.target == "postgres" ? "analyzed-after-native-fixture-load" : "engine-managed", Queries = results, BulkPlans = bulkPlans };
    }

    private static async Task<string[]> InspectSqlServerBulkPlansAsync(DbConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (16) CONVERT(nvarchar(max), p.query_plan)
            FROM sys.dm_exec_query_stats AS s
            CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS t
            CROSS APPLY sys.dm_exec_query_plan(s.plan_handle) AS p
            WHERE p.dbid = DB_ID() AND (t.text LIKE 'UPDATE target SET %' OR t.text LIKE 'INSERT INTO %')
                AND t.text LIKE '%#__Metrics_Batch%' AND p.query_plan IS NOT NULL
            """;
        var plans = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token)) plans.Add(reader.GetString(0));
        }

        plans.ShouldNotBeEmpty("the production bulk probe must leave inspectable SQL Server plans");
        foreach (var plan in plans.Distinct(StringComparer.Ordinal))
        {
            var xml = XDocument.Parse(plan);
            var targetReads = xml.Descendants().Where(element => element.Name.LocalName == "RelOp"
                && element.Descendants().Any(child => child.Name.LocalName == "Object" && child.Attribute("Table")?.Value == "[__Metrics_Records]"));
            if (xml.Descendants().Any(element => element.Name.LocalName == "StmtSimple" && element.Attribute("StatementType")?.Value == "UPDATE"))
                targetReads.ShouldContain(element => element.Attribute("PhysicalOp").Value.Contains("Seek", StringComparison.Ordinal));
            targetReads.ShouldAllBe(element => element.Attribute("PhysicalOp").Value != "Table Scan"
                && element.Attribute("PhysicalOp").Value != "Index Scan" && element.Attribute("PhysicalOp").Value != "Clustered Index Scan");
        }

        var result = plans.Distinct(StringComparer.Ordinal).ToArray();
        var path = Path.Combine(FindRepositoryRoot(), "artifacts", "metrics-storage", "node-specific", "plans", "sqlserver", "bulk.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { Plans = result }), token);
        return result;
    }

    /// <summary>Checks cached plans from a real SQL Server provider batch without constructing the large fixture.</summary>
    /// <example><code>await host.InspectBulkWritePlansAsync();</code></example>
    public async Task InspectBulkWritePlansAsync(CancellationToken token = default)
    {
        await using var scope = this.services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsDbContext>();
        await db.Database.OpenConnectionAsync(token);
        await InspectSqlServerBulkPlansAsync(db.Database.GetDbConnection(), token);
    }

    /// <summary>Deletes only this fixture's disposable resources.</summary>
    /// <example><code>await host.DisposeAsync();</code></example>
    public async ValueTask DisposeAsync()
    {
        if (this.services is not null)
        {
            if (this.target != "litedb")
            {
                await using var scope = this.services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<MetricsDbContext>().Database.EnsureDeletedAsync();
            }

            await this.services.DisposeAsync();
        }

        this.directory.Delete(true);
    }

    private async Task<object> InspectNativeAsync(MetricsStorageState state, string stream, CancellationToken token)
    {
        var database = new LiteDbFeatureDatabase(this.services.GetRequiredService<IServiceScopeFactory>(), this.nativeOptions);
        return await database.InspectAsync(db =>
        {
            var rows = db.GetCollection<global::LiteDB.BsonDocument>(this.nativeOptions.CollectionPrefix + "_records");
            var prefix = ((ulong)state.Generation).ToString("x16") + "02" + stream;
            var end = PrefixEnd(prefix);
            var checkpoints = ((ulong)state.Generation).ToString("x16") + "01" + MetricsStorageIdentity.Hash("qualification");
            var node = checkpoints + MetricsStorageIdentity.Hash("node", state.NodeId);
            var run = checkpoints + state.WriterRunId.ToString("N");
            var resource = checkpoints + MetricsStorageIdentity.Hash("shared-qualification", "0");
            var ownership = checkpoints + ((int)MetricsOwnershipKind.SharedResource).ToString("x2");
            var plans = new List<string>();
            foreach (var path in new[]
            {
                (Index: "HistoryIndex", Lower: prefix, Upper: end),
                (Index: "SourceIndex", Lower: ((ulong)state.Generation).ToString("x16") + "01" + MetricsStorageIdentity.Hash("qualification"), Upper: PrefixEnd(((ulong)state.Generation).ToString("x16") + "01" + MetricsStorageIdentity.Hash("qualification"))),
                (Index: "NodeCheckpointIndex", Lower: node, Upper: PrefixEnd(node)),
                (Index: "RunCheckpointIndex", Lower: run, Upper: PrefixEnd(run)),
                (Index: "ResourceCheckpointIndex", Lower: resource, Upper: PrefixEnd(resource)),
                (Index: "OwnershipCheckpointIndex", Lower: ownership, Upper: PrefixEnd(ownership)),
                (Index: "ExpiryIndex", Lower: "0", Upper: "1"),
                (Index: "GenerationIndex", Lower: "0", Upper: ((ulong)state.Generation).ToString("x16"))
            })
            {
                var plan = rows.Query().Where(global::LiteDB.BsonExpression.Create("$." + path.Index + " > @0 AND $." + path.Index + " < @1", path.Lower, path.Upper))
                    .OrderBy("$." + path.Index).Select(global::LiteDB.BsonExpression.Create("{ _id: $._id }")).Limit(33).GetPlan().ToString();
                plan.ShouldContain(path.Index); plan.ShouldNotContain("FULL SCAN");
                plans.Add(plan);
            }

            return (object)new { Engine = "litedb", EngineVersion = typeof(global::LiteDB.LiteDatabase).Assembly.GetName().Version?.ToString(), Collections = 2, Plans = plans };
        }, token);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(Environment.CurrentDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "bITdevKit.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root unavailable.");
    }

    private static DirectoryInfo CreateResourceDirectory()
    {
        var root = new DirectoryInfo(Environment.CurrentDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "bITdevKit.slnx"))) root = root.Parent;
        if (root is null) throw new InvalidOperationException("Cannot locate qualification resource root.");
        return Directory.CreateDirectory(Path.Combine(root.FullName, "artifacts", "metrics-storage", "temporary", Guid.NewGuid().ToString("N")));
    }

    private static void AssertPostgresCandidates(JsonElement node)
    {
        if (node.TryGetProperty("Index Name", out var name) && name.GetString().Contains("Generation_Kind", StringComparison.OrdinalIgnoreCase))
        {
            var rows = node.GetProperty("Actual Rows").GetDouble();
            var removed = node.TryGetProperty("Rows Removed by Filter", out var filtered) ? filtered.GetDouble() : 0;
            (rows + removed).ShouldBeLessThanOrEqualTo(33);
        }

        if (node.TryGetProperty("Plans", out var children)) foreach (var child in children.EnumerateArray()) AssertPostgresCandidates(child);
    }

    private static string PrefixEnd(string value)
    {
        var characters = value.ToCharArray();
        for (var index = characters.Length - 1; index >= 0; index--)
        {
            var digit = "0123456789abcdef".IndexOf(characters[index]);
            if (digit == 15) continue;
            characters[index] = "0123456789abcdef"[digit + 1];
            return new string(characters, 0, index + 1);
        }

        throw new ArgumentException("Invalid proof prefix.");
    }
}

/// <summary>Captures a bounded list of actual header SELECT statements for native plan inspection.</summary>
/// <example><code>options.AddInterceptors(capture);</code></example>
public sealed class MetricsStoragePlanCaptureInterceptor : DbCommandInterceptor
{
    private readonly List<MetricsStorageCapturedCommand> commands = [];
    private bool enabled;

    /// <summary>Starts a bounded capture window.</summary>
    /// <example><code>capture.Start();</code></example>
    public void Start() { this.commands.Clear(); this.enabled = true; }

    /// <summary>Closes capture and detaches recorded SQL and scalar parameters.</summary>
    /// <example><code>var commands = capture.Stop();</code></example>
    public IReadOnlyList<MetricsStorageCapturedCommand> Stop() { this.enabled = false; return this.commands.ToArray(); }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (this.enabled && this.commands.Count < 32 && command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && command.CommandText.Contains("__Metrics_Records", StringComparison.Ordinal) && !command.CommandText.Contains("PayloadJson", StringComparison.Ordinal))
            this.commands.Add(new(command.CommandText, command.Parameters.Cast<DbParameter>().Select(parameter => new MetricsStorageCapturedParameter(parameter.ParameterName, parameter.DbType, parameter.Value)).ToArray()));
        return ValueTask.FromResult(result);
    }
}

/// <summary>Contains detached production SQL without connection credentials.</summary>
/// <param name="Sql">The exact header query.</param>
/// <param name="Parameters">Its bounded scalar parameters.</param>
/// <example><code>var sql = capture.Stop()[0].Sql;</code></example>
public sealed record MetricsStorageCapturedCommand(string Sql, IReadOnlyList<MetricsStorageCapturedParameter> Parameters);

/// <summary>Retains the scalar binding needed to inspect an actual query plan.</summary>
/// <param name="Name">The parameter name.</param>
/// <param name="Type">The provider-independent database type.</param>
/// <param name="Value">The detached scalar value.</param>
/// <example><code>var parameter = query.Parameters[0];</code></example>
public sealed record MetricsStorageCapturedParameter(string Name, DbType Type, object Value);
