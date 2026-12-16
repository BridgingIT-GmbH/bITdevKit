// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using BridgingIT.DevKit.Tests.Secrets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SQLitePCL;

/// <summary>Collects plans for actual EF queries without recording command parameters in artifacts.</summary>
/// <example><code>options.AddInterceptors(new SecretsScaleCapture("sqlite"));</code></example>
public sealed class SecretsScaleCapture(string engine) : DbCommandInterceptor
{
    private readonly List<Query> queries = [];
    private bool enabled;
    private int calls;
    private long writes;

    internal async Task AssertRewrapAsync(ISecretService service)
    {
        this.calls = 0;
        this.writes = 0;
        this.queries.Clear();
        this.enabled = true;
        try
        {
            (await service.RewrapEncryptionKeyAsync()).IsSuccess.ShouldBeTrue();
        }
        finally
        {
            this.enabled = false;
        }

        this.calls.ShouldBe(2);
        this.writes.ShouldBe(1);
        var sql = this.queries.Single().Sql;
        sql.ShouldContain("__Secrets_EncryptionKeys");
        sql.ShouldNotContain("__Secrets_Names");
        sql.ShouldNotContain("__Secrets_Versions");
    }

    /// <summary>Runs a single untimed operation and checks indexed access using that operation's bindings.</summary>
    /// <example><code>var evidence = await capture.InspectAsync(connection, "history", readHistory);</code></example>
    public async Task<SecretScaleEvidence> InspectAsync(DbConnection connection, string operation, Func<Task> run)
    {
        this.calls = 0;
        this.writes = 0;
        this.queries.Clear();
        this.enabled = true;
        try
        {
            await run();
        }
        finally
        {
            this.enabled = false;
        }

        this.queries.ShouldNotBeEmpty();
        var plans = new List<string>();
        var examined = this.writes;
        foreach (var query in this.queries)
        {
            query.Sql.ShouldNotContain("OFFSET");
            if (operation is "first-page" or "deep-page" or "history" or "expiry")
            {
                query.Sql.ShouldNotContain("Payload");
            }

            await using var command = connection.CreateCommand();
            foreach (var binding in query.Bindings)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = binding.Name;
                parameter.DbType = binding.Type;
                parameter.Value = binding.Value;
                command.Parameters.Add(parameter);
            }

            plans.Add(query.Sql);
            examined += engine switch
            {
                "postgres" => await ExplainPostgresAsync(command, query.Sql, plans),
                "sqlserver" => await ExplainSqlServerAsync(command, query.Sql, plans),
                _ => await ExplainSqliteAsync(command, query.Sql, plans)
            };
        }

        var method = engine switch
        {
            "postgres" => "Index matches and rejected rows from EXPLAIN ANALYZE, plus affected writes",
            "sqlserver" => "Rows read by index operators in STATISTICS XML, plus affected writes",
            _ => "Indexed matches on contiguous fixture ranges, plus affected writes. Full-scan and VM steps checked separately."
        };
        return new(this.calls, examined, method, plans.Distinct().ToArray());
    }

    /// <inheritdoc />
    /// <example><code>options.AddInterceptors(capture);</code></example>
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (this.enabled)
        {
            this.calls++;
            var sql = command.CommandText.TrimStart();
            if (sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                this.queries.Add(new(sql, command.Parameters.Cast<DbParameter>()
                    .Select(p => new Binding(p.ParameterName, p.DbType, p.Value)).ToArray()));
            }
        }

        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    /// <example><code>options.AddInterceptors(capture);</code></example>
    public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        if (this.enabled && !command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            this.writes += Math.Max(eventData.RecordsAffected, eventData.ReadCount);
        }

        return result;
    }

    /// <inheritdoc />
    /// <example><code>options.AddInterceptors(capture);</code></example>
    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        if (this.enabled)
        {
            this.calls++;
            this.writes += Math.Max(result, 0);
        }

        return ValueTask.FromResult(result);
    }

    private static async Task<long> ExplainSqliteAsync(DbCommand command, string sql, List<string> plans)
    {
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        var accesses = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                accesses.Add(reader.GetString(3));
            }
        }

        accesses.ShouldContain(access => access.Contains("SEARCH", StringComparison.Ordinal));
        accesses.ShouldNotContain(access => access.StartsWith("SCAN ", StringComparison.Ordinal) || access.Contains("TEMP B-TREE", StringComparison.Ordinal));
        plans.AddRange(accesses);

        // The bundled SQLite build lacks sqlite3_stmt_scanstatus. This fixture has contiguous ranges,
        // with no deleted rows. The VM budget also catches an index walk from the start of a prefix.
        command.CommandText = sql;
        await using var matches = (SqliteDataReader)await command.ExecuteReaderAsync();
        var rows = 0;
        var steps = 0;
        var scans = 0;
        while (await matches.ReadAsync())
        {
            rows++;
            steps = raw.sqlite3_stmt_status(matches.Handle, raw.SQLITE_STMTSTATUS_VM_STEP, 0);
            scans = raw.sqlite3_stmt_status(matches.Handle, raw.SQLITE_STMTSTATUS_FULLSCAN_STEP, 0);
        }

        scans.ShouldBe(0);
        steps.ShouldBeLessThan(5000);
        plans.Add($"Matched {rows}, full-scan steps {scans}, VM steps through last match {steps}");
        return rows;
    }

    private static async Task<long> ExplainPostgresAsync(DbCommand command, string sql, List<string> plans)
    {
        command.CommandText = "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql;
        using var json = JsonDocument.Parse((string)await command.ExecuteScalarAsync());
        var indexes = new List<string>();
        var rows = Visit(json.RootElement[0].GetProperty("Plan"));
        indexes.ShouldNotBeEmpty();
        plans.AddRange(indexes);
        return rows;

        long Visit(JsonElement node)
        {
            var type = node.GetProperty("Node Type").GetString();
            type.ShouldNotBe("Seq Scan");
            var examined = 0L;
            if (node.TryGetProperty("Index Name", out var index))
            {
                var matched = node.GetProperty("Actual Rows").GetInt64();
                var removed = node.TryGetProperty("Rows Removed by Filter", out var count) ? count.GetInt64() : 0L;
                examined = (matched + removed) * node.GetProperty("Actual Loops").GetInt64();
                indexes.Add($"{type} {index.GetString()}, examined {examined}");
            }

            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                {
                    examined += Visit(child);
                }
            }

            return examined;
        }
    }

    private static async Task<long> ExplainSqlServerAsync(DbCommand command, string sql, List<string> plans)
    {
        command.CommandText = "SET STATISTICS XML ON; " + sql + "; SET STATISTICS XML OFF;";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.NextResultAsync())
        {
            if (reader.FieldCount != 1 || !await reader.ReadAsync())
            {
                continue;
            }

            var value = reader.GetValue(0);
            var xml = XDocument.Parse(value is System.Data.SqlTypes.SqlXml data ? data.Value : value.ToString());
            var accesses = xml.Descendants().Where(node => node.Name.LocalName == "RelOp" &&
                node.Elements().Any(child => child.Name.LocalName == "IndexScan")).ToArray();
            accesses.ShouldNotBeEmpty();
            var examined = 0L;
            foreach (var access in accesses)
            {
                var type = access.Attribute("PhysicalOp").Value;
                type.ShouldContain("Seek");
                var index = access.Descendants().First(node => node.Name.LocalName == "Object").Attribute("Index")?.Value;
                var counters = access.Descendants().Where(node => node.Name.LocalName == "RunTimeCountersPerThread").ToArray();
                counters.ShouldNotBeEmpty();
                var rows = counters.Sum(node => long.Parse((node.Attribute("ActualRowsRead") ?? node.Attribute("ActualRows")).Value, CultureInfo.InvariantCulture));
                plans.Add($"{type} {index}, examined {rows}");
                examined += rows;
            }

            return examined;
        }

        throw new InvalidOperationException("SQL Server returned no runtime plan.");
    }

    private sealed record Binding(string Name, DbType Type, object Value);

    private sealed record Query(string Sql, Binding[] Bindings);
}
