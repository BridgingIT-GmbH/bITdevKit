// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Benchmarks;

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Application.Storage;
using Common;
using Infrastructure.EntityFramework;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

public static partial class StorageDimensionsQualification
{
    private const int PagingTake = 50;
    private const int PagingMatches = 6_000;
    private const string PagingContainer = "scope00";

    /// <summary>Measures the current tuple sort and optionally an ordered page with a database or neighbor tie check.</summary>
    /// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --blob-paging-qualification --output artifacts/blob-storage-hardening/paging</code></example>
    public static async Task RunBlobPagingAsync(string[] args)
    {
        var output = Argument(args, "--output", Path.Combine("artifacts", "blob-storage-hardening", "paging"));
        var engine = Argument(args, "--engine", "all");
        var tieCheck = Argument(args, "--tie-check", "database");
        var variantCount = args.Contains("--tuple-only") ? 1 : 2;
        if (engine is not ("all" or "sqlserver" or "postgres" or "sqlite"))
            throw new ArgumentException($"Unsupported engine: {engine}");
        if (tieCheck is not ("database" or "neighbor"))
            throw new ArgumentException($"Unsupported paging tie check: {tieCheck}");

        string[] engines = engine == "all" ? ["sqlserver", "postgres", "sqlite"] : [engine];
        foreach (var provider in engines)
        {
            var sqliteFile = provider == "sqlite" ? Path.Combine(Path.GetTempPath(), $"bdk-blob-paging-{Guid.NewGuid():N}.db") : null;
            try
            {
                await MeasureBlobPagingAsync(provider, Path.Combine(output, provider), sqliteFile, tieCheck, variantCount);
            }
            finally
            {
                if (sqliteFile is not null)
                {
                    SqliteConnection.ClearAllPools();
                    File.Delete(sqliteFile);
                }
            }
        }
    }

    private static async Task MeasureBlobPagingAsync(string engine, string output, string sqliteFile, string tieCheck, int variantCount)
    {
        Directory.CreateDirectory(output);
        const string database = "blob_paging_qualification";
        await using var sql = engine == "sqlserver"
            ? new MsSqlBuilder("mcr.microsoft.com/mssql/server:2019-latest").Build() : null;
        await using var postgres = engine == "postgres"
            ? new PostgreSqlBuilder("postgres:16-alpine").WithDatabase(database)
                .WithCreateParameterModifier(parameters => parameters.Cmd = ["postgres", "-c", "fsync=on"]).Build() : null;
        if (sql is not null)
        {
            await sql.StartAsync();
            await using var master = new SqlConnection(sql.GetConnectionString());
            await master.OpenAsync();
            await using var create = master.CreateCommand();
            create.CommandText = $"CREATE DATABASE [{database}] COLLATE SQL_Latin1_General_CP1_CI_AS";
            await create.ExecuteNonQueryAsync();
        }

        if (postgres is not null) await postgres.StartAsync();

        var connectionString = engine switch
        {
            "sqlserver" => new SqlConnectionStringBuilder(sql.GetConnectionString()) { InitialCatalog = database }.ConnectionString,
            "postgres" => postgres.GetConnectionString(),
            "sqlite" => new SqliteConnectionStringBuilder { DataSource = sqliteFile }.ConnectionString,
            _ => throw new ArgumentException($"Unsupported engine: {engine}")
        };
        var probe = new PagingCommandCapture();
        await using var services = new ServiceCollection().AddDbContext<DimensionsQualificationContext>(options =>
        {
            if (engine == "sqlserver") options.UseSqlServer(connectionString);
            else if (engine == "postgres") options.UseNpgsql(connectionString);
            else options.UseSqlite(connectionString);
            options.AddInterceptors(probe);
        }).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<DimensionsQualificationContext>();
        await context.Database.EnsureCreatedAsync();
        await context.Database.OpenConnectionAsync();
        var connection = context.Database.GetDbConnection();
        var version = connection.ServerVersion;
        var collation = engine switch
        {
            "sqlserver" => "SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID(N'__Storage_Blobs') AND name = 'Name'",
            "postgres" => "SELECT datcollate FROM pg_database WHERE datname = current_database()",
            _ => "SELECT 'BINARY'"
        };
        await using var metadata = connection.CreateCommand();
        metadata.CommandText = collation;
        var nameCollation = Convert.ToString(await metadata.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        var cutoff = DateTimeOffset.UtcNow;
        var previous = 0;
        var results = new List<PagingSample>();
        foreach (var owners in new[] { 10_000, 100_000, 500_000, 1_000_000 })
        {
            await SeedPagingOwnersAsync(connection, engine, previous, owners);
            previous = owners;
            if (await context.StorageBlobs.CountAsync() != owners) throw new InvalidOperationException("Paging fixture size mismatch.");
            var actualMatches = await context.StorageBlobs.CountAsync(blob => blob.Container == PagingContainer);
            if (actualMatches != PagingMatches) throw new InvalidOperationException("Paging prefix population mismatch.");
            Console.WriteLine($"{engine} {version} {nameCollation}: {owners:N0} owners, {actualMatches:N0} prefix matches.");

            foreach (var (position, anchor) in new (string, string)[]
            {
                ("first", null), ("deep", PagingName(PagingMatches * 9 / 10 - 1))
            })
            {
                var firstExpected = position == "first" ? 0 : PagingMatches * 9 / 10;
                var expected = Enumerable.Range(firstExpected, PagingTake + 1).Select(PagingName).ToArray();
                for (var variant = 0; variant < variantCount; variant++)
                {
                    if (!(await ReadAsync(variant == 1)).SequenceEqual(expected))
                        throw new InvalidOperationException("A paging variant returned an unexpected key or count.");
                }

                var times = new[] { new List<double>(), new List<double>() };
                for (var warmup = 0; warmup < 20; warmup++)
                {
                    for (var variant = 0; variant < variantCount; variant++)
                    {
                        await ReadAsync(variant == 1);
                    }
                }

                for (var run = 0; run < 5; run++)
                {
                    for (var offset = 0; offset < variantCount; offset++)
                    {
                        var variant = (run + offset) % variantCount;
                        for (var iteration = 0; iteration < 100; iteration++)
                        {
                            var start = Stopwatch.GetTimestamp();
                            await ReadAsync(variant == 1);
                            times[variant].Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                        }
                    }
                }

                for (var variant = 0; variant < variantCount; variant++)
                {
                    var label = variant == 0 ? "tuple" : $"{tieCheck}-probe";
                    var tag = $"{owners}-{position}-{label}";
                    probe.Tag = tag;
                    await ReadAsync(variant == 1);
                    probe.Tag = null;
                    var captured = probe.Commands.ToArray();
                    probe.Commands.Clear();
                    await CapturePlansAsync(scopes, engine, output, captured, captureSqlServerIo: true);
                    var ordered = times[variant].Order().ToArray();
                    var sample = new PagingSample(engine, version, nameCollation, owners, actualMatches, position, label,
                        captured.Length, ordered[249], ordered[474], tag);
                    results.Add(sample);
                    Console.WriteLine($"{tag}: p50={sample.P50Ms:F3} ms p95={sample.P95Ms:F3} ms, commands={sample.Commands}");
                }

                await WriteAsync(output, "results.json", results);

                async Task<string[]> ReadAsync(bool useProbe)
                {
                    await using var readScope = scopes.CreateAsyncScope();
                    var databaseContext = readScope.ServiceProvider.GetRequiredService<DimensionsQualificationContext>();
                    var rows = engine == "sqlite"
                        ? databaseContext.StorageBlobs.FromSqlRaw("""SELECT * FROM "__Storage_Blobs" WHERE "ExpiresAt" IS NULL OR "ExpiresAt" > {0}""",
                            new SqliteParameter("@cutoff", cutoff))
                        : databaseContext.StorageBlobs.Where(row => row.ExpiresAt == null || row.ExpiresAt > cutoff);
                    var prefix = "page/";
                    var container = PagingContainer;
                    var hash = HashHelper.ComputeSha256(container);
                    rows = rows.AsNoTracking().Where(row => row.ContainerHash == hash && row.Container == container && row.Name.StartsWith(prefix));
                    if (anchor is not null)
                    {
                        var anchorHash = HashHelper.ComputeSha256(anchor);
                        rows = useProbe
                            ? rows.Where(row => string.Compare(row.Name, anchor) >= 0 &&
                                (string.Compare(row.Name, anchor) > 0 || string.Compare(row.NameHash, anchorHash) > 0))
                            : rows.Where(row => string.Compare(row.Name, anchor) > 0 ||
                                (row.Name == anchor && string.Compare(row.NameHash, anchorHash) > 0));
                    }

                    if (useProbe)
                    {
                        var orderedWindow = rows.OrderBy(row => row.Name).Take(PagingTake + 1);
                        var ties = tieCheck == "database"
                            ? orderedWindow.GroupBy(row => row.Name).Where(group => group.Count() > 1).Select(group => group.Key)
                            : null;
                        var window = await Project(orderedWindow, ties).ToListAsync();
                        var hasTies = tieCheck == "database" ? window.Exists(row => row.HasPeer) : HasPossiblePagingTies(window);
                        if (!hasTies) return window.Select(row => row.Name).ToArray();
                        var names = window.Select(row => row.Name).Distinct(StringComparer.Ordinal).ToArray();
                        rows = rows.Where(row => names.Contains(row.Name));
                    }

                    var tuple = await Project(rows.OrderBy(row => row.Name).ThenBy(row => row.NameHash), null).Take(PagingTake + 1).ToListAsync();
                    return tuple.Select(row => row.Name).ToArray();
                }
            }
        }

        static IQueryable<PagingRow> Project(IQueryable<StorageBlob> rows, IQueryable<string> ties) => ties is null
            ? rows.Select(row => new PagingRow(row.Container, row.Name, row.Length, row.ContentTypeMimeType, row.ContentHash, row.ETag,
                row.CreatedAt, row.LastModifiedAt, row.ExpiresAt, row.PropertiesJson, row.TransformMetadataJson, row.DimensionsJson, false))
            : rows.Select(row => new PagingRow(row.Container, row.Name, row.Length, row.ContentTypeMimeType, row.ContentHash, row.ETag,
                row.CreatedAt, row.LastModifiedAt, row.ExpiresAt, row.PropertiesJson, row.TransformMetadataJson, row.DimensionsJson,
                ties.Contains(row.Name)));
    }

    private static async Task SeedPagingOwnersAsync(DbConnection connection, string engine, int start, int end)
    {
        if (connection is SqliteConnection sqlite)
        {
            sqlite.CreateFunction<string, byte[]>("bdk_sha256", value => Convert.FromHexString(HashHelper.ComputeSha256(value)), isDeterministic: true);
        }

        await using var command = connection.CreateCommand();
        command.CommandTimeout = 180;
        command.CommandText = engine switch
        {
            "sqlserver" => """
                WITH d(n) AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) v(n)),
                     s AS (SELECT TOP (@count) @start + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
                           FROM d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d x CROSS JOIN d y CROSS JOIN d z),
                     k AS (SELECT RIGHT(REPLICATE('0',32) + CONVERT(varchar(20), n),32) AS id,
                                  CASE WHEN n < 6000 THEN 'scope00' ELSE 'scope01' END AS container,
                                  'page/' + RIGHT(REPLICATE('0',10) + CONVERT(varchar(20), n),10) AS name FROM s)
                INSERT INTO dbo.__Storage_Blobs ([Id], [Container], [Name], [ContainerHash], [NameHash], [Length], [CreatedAt], [LastModifiedAt], [ConcurrencyVersion])
                SELECT id, container, name, HASHBYTES('SHA2_256', container),
                       HASHBYTES('SHA2_256', name), 0, SYSUTCDATETIME(), SYSUTCDATETIME(), NEWID() FROM k;
                UPDATE STATISTICS dbo.__Storage_Blobs WITH FULLSCAN;
                """,
            "postgres" => """
                WITH k AS (SELECT lpad(n::text,32,'0') AS id, CASE WHEN n < 6000 THEN 'scope00' ELSE 'scope01' END AS container,
                                  'page/' || lpad(n::text,10,'0') AS name FROM generate_series(@start, @end - 1) AS n)
                INSERT INTO "__Storage_Blobs" ("Id", "Container", "Name", "ContainerHash", "NameHash", "Length", "CreatedAt", "LastModifiedAt", "ConcurrencyVersion")
                SELECT id, container, name, sha256(convert_to(container,'UTF8')),
                       sha256(convert_to(name,'UTF8')), 0, now(), now(), gen_random_uuid() FROM k;
                ANALYZE "__Storage_Blobs";
                """,
            _ => """
                WITH RECURSIVE s(n) AS (SELECT @start UNION ALL SELECT n + 1 FROM s WHERE n + 1 < @end),
                     k AS (SELECT printf('%032d', n) AS id, CASE WHEN n < 6000 THEN 'scope00' ELSE 'scope01' END AS container,
                                  printf('page/%010d', n) AS name FROM s)
                INSERT INTO "__Storage_Blobs" ("Id", "Container", "Name", "ContainerHash", "NameHash", "Length", "CreatedAt", "LastModifiedAt", "ConcurrencyVersion")
                SELECT id, container, name, bdk_sha256(container), bdk_sha256(name), 0,
                       '2026-01-01 00:00:00+00:00', '2026-01-01 00:00:00+00:00', '00000000-0000-0000-0000-000000000001' FROM k;
                ANALYZE "__Storage_Blobs";
                """
        };
        AddParameter("@start", start);
        if (engine == "sqlserver") AddParameter("@count", end - start);
        else AddParameter("@end", end);
        await command.ExecuteNonQueryAsync();

        void AddParameter(string name, int value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    private static string PagingName(int index) => $"page/{index:D10}";

    private static bool HasPossiblePagingTies(List<PagingRow> window)
    {
        string previous = null;
        foreach (var row in window)
        {
            if (row.Name.Any(character => !char.IsAscii(character)) || string.Equals(previous, row.Name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            previous = row.Name;
        }

        return false;
    }

    private sealed record PagingRow(string Container, string Name, long Length, string ContentType, string ContentHash,
        string ETag, DateTimeOffset CreatedAt, DateTimeOffset ModifiedAt, DateTimeOffset? ExpiresAt, string Properties,
        string TransformMetadata, string Dimensions, bool HasPeer);

    private sealed record PagingSample(string Engine, string Version, string Collation, int Owners, int Matches, string Position,
        string Variant, int Commands, double P50Ms, double P95Ms, string PlanTag);

    private sealed class PagingCommandCapture : DbCommandInterceptor
    {
        /// <summary>Labels the next commands to record. Null disables capture.</summary>
        /// <example><code>capture.Tag = "10000-first-tuple";</code></example>
        public string Tag { get; set; }

        /// <summary>Gets the commands and parameter values for the current case.</summary>
        /// <example><code>var commands = capture.Commands.ToArray();</code></example>
        public List<QualificationQuery> Commands { get; } = [];

        /// <summary>Captures the SQL used by the current page before the command runs.</summary>
        /// <example><code>options.AddInterceptors(capture);</code></example>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (this.Tag is not null)
            {
                this.Commands.Add(new(this.Tag, command.CommandText, command.Parameters.Cast<DbParameter>().Select(parameter =>
                    new QualificationParameter(parameter.ParameterName, parameter.DbType, parameter.Value, parameter.Size,
                        parameter.Precision, parameter.Scale, parameter is ICloneable cloneable ? (DbParameter)cloneable.Clone() : null)).ToArray()));
            }

            return ValueTask.FromResult(result);
        }
    }
}
