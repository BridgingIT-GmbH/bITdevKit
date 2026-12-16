// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using System.Security.Cryptography;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets;
using BridgingIT.DevKit.Tests.Secrets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets.SecretDatabaseFixture;

/// <summary>Qualifies file-backed SQLite and dedicated SQL Server and PostgreSQL databases.</summary>
/// <example><code>dotnet test --filter Category=SecretsScale</code></example>
[Collection("SecretsScale")]
[Trait("IntegrationPhase", "11")]
public sealed class SecretsScaleTests(SecretDatabaseFixture fixture) : IClassFixture<SecretDatabaseFixture>
{
    /// <summary>Checks query plans and workload measurements on each supported relational engine.</summary>
    /// <example><code>await tests.RunAsync_MixedVersions_UsesIndexedAccess("sqlite", 10000);</code></example>
    [Theory]
    [InlineData("sqlite", 10_000)]
    [InlineData("sqlite", 100_000)]
    [InlineData("postgres", 10_000)]
    [InlineData("postgres", 100_000)]
    [InlineData("sqlserver", 10_000)]
    [InlineData("sqlserver", 100_000)]
    [Trait("Category", "SecretsScale")]
    public async Task RunAsync_MixedVersions_UsesIndexedAccess(string engine, int count)
    {
        var capture = new SecretsScaleCapture(engine);
        var services = new ServiceCollection();
        var register = await fixture.CreateAsync(engine);
        register(services);
        services.ConfigureDbContext<ContractContext>(options => options.AddInterceptors(capture));
        var keys = new Dictionary<string, byte[]> { ["active"] = RandomNumberGenerator.GetBytes(32) };
        services.AddSecrets(s => s.WithEntityFramework<ContractContext>(db => db.WithEncryption(true, "active", keys)).AllowSecretOperations());
        await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ContractContext>();
        var sut = host.GetRequiredService<ManagedSecretStore>();
        var repository = (EntityFrameworkSecretsProvider<ContractContext>)sut.Repository;
        try
        {
            await db.Database.OpenConnectionAsync();
            await SeedAsync(db, engine, count);
            await SecretsScaleFixture.RunAsync(engine, count, sut,
                async (from, until, size) => (await repository.ListExpiringAsync(from, until, size)).Value.Items.Select(item => item.Name).ToArray(),
                (operation, run) => capture.InspectAsync(db.Database.GetDbConnection(), operation, run),
                () => VerifyAsync(db, engine, count));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Measures one verified key change without scanning any name or version.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RewrapEncryptionKeyAsync_Large</code></example>
    [Theory]
    [InlineData(10_000)]
    [InlineData(100_000)]
    [Trait("Feature", "SecretsEncryption")]
    [Trait("Category", "SecretsScale")]
    public async Task RewrapEncryptionKeyAsync_LargeSqlStore_ReadsAndUpdatesOnlyOneKey(int count)
    {
        var register = await fixture.CreateAsync("sqlserver");
        var capture = new SecretsScaleCapture("sqlserver");
        using var original = CertificateEncryptionTests.Issue();
        using var replacement = CertificateEncryptionTests.Issue();
        using var initial = CertificateEncryptionTests.Open(register, original);
        var encrypted = await initial.GetRequiredService<ISecretEncryptionService>().EncryptAsync("value", "field");
        await using var scope = initial.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ContractContext>();
        try
        {
            await db.Database.OpenConnectionAsync();
            await SeedAsync(db, "sqlserver", count);
            using var operatorHost = CertificateEncryptionTests.Open(services =>
            {
                register(services);
                services.ConfigureDbContext<ContractContext>(options => options.AddInterceptors(capture));
            }, replacement, original, writes: true);
            await capture.AssertRewrapAsync(operatorHost.GetRequiredService<ISecretService>());
            using var fresh = CertificateEncryptionTests.Open(register, replacement);
            var sut = fresh.GetRequiredService<ISecretEncryptionService>();
            (await sut.DecryptAsync(encrypted.Value, "field")).Value.ShouldBe("value");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static async Task SeedAsync(ContractContext db, string engine, int count)
    {
        // Each transaction generates exactly 1,000 names and 5,000 versions, without tracking any entities.
        var suffix = engine switch
        {
            "sqlite" => "printf('%06d', i)",
            "postgres" => "lpad(i::text, 6, '0')",
            _ => "RIGHT('000000' + CAST(i AS varchar(6)), 6)"
        };
        var concat = engine == "sqlserver" ? "+" : "||";
        var yes = engine == "postgres" ? "TRUE" : "1";
        var no = engine == "postgres" ? "FALSE" : "0";
        var text = engine switch { "sqlite" => "X'76616C7565'", "postgres" => "decode('76616C7565','hex')", _ => "0x76616C7565" };
        var bytes = engine switch { "sqlite" => "X'00FF'", "postgres" => "decode('00FF','hex')", _ => "0x00FF" };
        var sql = $$"""
            WITH digits(d) AS (
                SELECT 0 UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4
                UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9
            ), ids(i) AS (
                SELECT @start + a.d*100 + b.d*10 + c.d + 1 FROM digits a CROSS JOIN digits b CROSS JOIN digits c
            ), data AS (
                SELECT i, CASE WHEN i <= @other THEN 'Other-' ELSE 'Shipping-' END {{concat}} {{suffix}} AS keyname FROM ids
            )
            INSERT INTO "__Secrets_Names" ("Name", "NormalizedName", "ConfigurationPath", "CurrentVersion", "Revision",
                "Enabled", "IsSecret", "IsBinary", "ExpiresAtUtc")
            SELECT keyname, UPPER(keyname), UPPER(keyname), 5, '00000000000000000000000000' {{concat}} {{suffix}},
                {{yes}}, {{yes}}, {{no}}, @epoch + CAST(i AS bigint) * 600000000 FROM data ORDER BY i;

            INSERT INTO "__Secrets_Versions" ("SecretId", "VersionNumber", "IsBinary", "IsSecret", "Encrypted", "Payload", "ExpiresAtUtc")
            SELECT n."SecretId", v, CASE WHEN v IN (2,4) THEN {{yes}} ELSE {{no}} END, {{yes}}, {{no}},
                CASE WHEN v IN (2,4) THEN {{bytes}} ELSE {{text}} END, n."ExpiresAtUtc"
            FROM "__Secrets_Names" n CROSS JOIN (SELECT 1 AS v UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5) versions
            WHERE n."SecretId" > @start AND n."SecretId" <= @start + 1000;
            """;
        for (var start = 0; start < count; start += 1000)
        {
            await using var transaction = await db.Database.GetDbConnection().BeginTransactionAsync();
            await using var command = transaction.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in new (string, object)[] { ("@start", start), ("@other", count / 10), ("@epoch", SecretsScaleFixture.Epoch.UtcTicks) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }

            (await command.ExecuteNonQueryAsync()).ShouldBe(6000);
            await transaction.CommitAsync();
        }

        if (engine == "sqlserver")
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS __Secrets_Names; UPDATE STATISTICS __Secrets_Versions;");
        }
        else
        {
            await db.Database.ExecuteSqlRawAsync("ANALYZE \"__Secrets_Names\"; ANALYZE \"__Secrets_Versions\";");
        }
    }

    private static async Task<IReadOnlyDictionary<string, long>> VerifyAsync(ContractContext db, string engine, int count)
    {
        var names = db.SecretNames.AsNoTracking();
        var versions = db.SecretVersions.AsNoTracking();
        (await names.CountAsync()).ShouldBe(count);
        (await versions.CountAsync()).ShouldBe(count * 5);
        (await versions.AnyAsync(v => !names.Any(n => n.SecretId == v.SecretId))).ShouldBeFalse();
        (await versions.GroupBy(v => v.SecretId).AnyAsync(group => group.Count() != 5)).ShouldBeFalse();
        if (engine == "sqlite")
        {
            return await SqliteIndexSizesAsync(db);
        }

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = engine switch
        {
            "postgres" => """
                SELECT indexrelname, pg_relation_size(indexrelid) FROM pg_stat_user_indexes
                WHERE relname IN ('__Secrets_Names', '__Secrets_Versions')
                """,
            _ => """
                SELECT i.name, SUM(p.used_page_count) * 8192 FROM sys.indexes i
                JOIN sys.dm_db_partition_stats p ON p.object_id = i.object_id AND p.index_id = i.index_id
                WHERE OBJECT_NAME(i.object_id) IN ('__Secrets_Names', '__Secrets_Versions')
                GROUP BY i.name
                """
        };
        var sizes = new Dictionary<string, long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            sizes.Add(reader.GetString(0), reader.GetInt64(1));
        }

        return sizes;
    }

    private static async Task<IReadOnlyDictionary<string, long>> SqliteIndexSizesAsync(ContractContext db)
    {
        // The bundled SQLite has no dbstat. Dropping each explicit index releases exactly its pages.
        // Do this after verification and roll back all schema changes in the disposable catalog.
        var sizes = new Dictionary<string, long>();
        var indexes = new List<string>();
        await using var transaction = await db.Database.GetDbConnection().BeginTransactionAsync();
        await using var command = transaction.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT name FROM sqlite_master WHERE type='index' AND sql IS NOT NULL
            AND tbl_name IN ('__Secrets_Names', '__Secrets_Versions')
            """;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                indexes.Add(reader.GetString(0));
            }
        }

        command.CommandText = "PRAGMA page_size";
        var size = (long)await command.ExecuteScalarAsync();
        foreach (var name in indexes)
        {
            command.CommandText = "PRAGMA freelist_count";
            var before = (long)await command.ExecuteScalarAsync();
            command.CommandText = $"DROP INDEX [{name}]";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "PRAGMA freelist_count";
            sizes.Add(name, ((long)await command.ExecuteScalarAsync() - before) * size);
        }

        await transaction.RollbackAsync();
        return sizes;
    }
}
