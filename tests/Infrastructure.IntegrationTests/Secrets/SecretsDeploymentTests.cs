namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets;

using System.Security.Cryptography;
using global::Azure;
using global::Azure.Security.KeyVault.Secrets;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ContractContext = SecretDatabaseFixture.ContractContext;

public sealed partial class CertificateEncryptionTests
{
    /// <summary>Proves recovery with a native SQL backup and independent certificate material, including a read-only runtime login.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RestoreAsync_NativeBackup</code></example>
    [Fact]
    public async Task RestoreAsync_NativeBackup_RequiresMatchingPrivateKey()
    {
        var register = await fixture.CreateAsync("sqlserver");
        using var certificate = Issue();
        using var wrong = Issue();
        using var deploy = Open(register, certificate, writes: true);
        await using var scope = deploy.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ContractContext>();
        var source = new SqlConnectionStringBuilder(db.Database.GetConnectionString());
        var dbName = source.InitialCatalog;
        var user = "reader" + Guid.NewGuid().ToString("N");
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "x!";
        await ExecuteAsync(source, $"""
            CREATE LOGIN [{user}] WITH PASSWORD = '{password}';
            CREATE USER [{user}] FOR LOGIN [{user}];
            GRANT SELECT ON dbo.__Secrets_Names TO [{user}];
            GRANT SELECT ON dbo.__Secrets_Versions TO [{user}];
            GRANT SELECT ON dbo.__Secrets_EncryptionKeys TO [{user}];
            DENY INSERT, UPDATE, DELETE ON dbo.__Secrets_EncryptionKeys TO [{user}];
            """);
        var runtime = new SqlConnectionStringBuilder(source.ConnectionString) { UserID = user, Password = password };
        using var restricted = Open(Sql(runtime), certificate);
        var sut = restricted.GetRequiredService<ISecretEncryptionService>();
        SecretFailure.Code(await sut.EncryptAsync(Value, Purpose)).ShouldBe("SecretDenied");
        (await deploy.GetRequiredService<ISecretService>().SetAsync("api", Value)).IsSuccess.ShouldBeTrue();
        var encrypted = await sut.EncryptAsync(Value, Purpose);
        encrypted.IsSuccess.ShouldBeTrue();
        (await restricted.GetRequiredService<ISecretProvider>().GetAsync("api")).Value.Reveal().ShouldBe(Value);
        using var denied = Open(Sql(runtime), wrong, certificate, writes: true);
        SecretFailure.Code(await denied.GetRequiredService<ISecretService>().RewrapEncryptionKeyAsync()).ShouldBe("SecretDenied");

        // All identifiers and paths below are generated inside this disposable SQL Server container.
        var restored = "restore" + Guid.NewGuid().ToString("N");
        var backup = $"/var/opt/mssql/data/{restored}.bak";
        var master = new SqlConnectionStringBuilder(source.ConnectionString) { InitialCatalog = "master" };
        await ExecuteAsync(master, $"BACKUP DATABASE [{dbName}] TO DISK = N'{backup}' WITH COPY_ONLY");
        await ExecuteAsync(master, $"""
            RESTORE DATABASE [{restored}] FROM DISK = N'{backup}'
            WITH MOVE N'{dbName}' TO N'/var/opt/mssql/data/{restored}.mdf',
                 MOVE N'{dbName}_log' TO N'/var/opt/mssql/data/{restored}_log.ldf'
            """);
        var copy = new SqlConnectionStringBuilder(source.ConnectionString) { InitialCatalog = restored };
        using var missing = Open(Sql(copy), wrong);
        SecretFailure.Code(await missing.GetRequiredService<ISecretProvider>().GetAsync("api")).ShouldBe("SecretEncryption");
        using var recovered = Open(Sql(copy), certificate);
        (await recovered.GetRequiredService<ISecretProvider>().GetAsync("api")).Value.Reveal().ShouldBe(Value);
        (await recovered.GetRequiredService<ISecretEncryptionService>().DecryptAsync(encrypted.Value, Purpose)).Value.ShouldBe(Value);
    }

    /// <summary>Reads the same logical names with separate SQL databases and an isolated direct Key Vault client.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_Deployment</code></example>
    [Fact]
    public async Task GetAsync_DeploymentSwitch_KeepsStoresIndependent()
    {
        var client = Substitute.For<SecretClient>();
        var vault = new Uri("https://shipping.vault.azure.net/");
        var calls = 0;
        client.GetSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            calls++;
            var name = call.ArgAt<string>(0);
            if (name == "denied")
            {
                return Task.FromException<Response<KeyVaultSecret>>(new RequestFailedException(403, "Denied"));
            }

            var properties = SecretModelFactory.SecretProperties(new Uri(vault, $"secrets/{name}/v1"), vault, name, "v1");
            var value = "production";
            if (name == "binary")
            {
                properties.ContentType = "application/octet-stream";
                value = Convert.ToBase64String("production"u8);
            }

            return Task.FromResult(Response.FromValue(SecretModelFactory.KeyVaultSecret(properties, value), null));
        });
        foreach (var environment in new[] { "local", "hosted", "test", "production" })
        {
            using var configuration = new ConfigurationManager();
            var sql = environment != "production";
            var services = new ServiceCollection();
            configuration["Secrets:Provider"] = sql ? "EntityFramework" : "AzureKeyVault";
            if (sql)
            {
                (await fixture.CreateAsync("sqlserver"))(services);
                configuration["Secrets:Encryption:ActiveKeyId"] = "primary";
                configuration["Secrets:Encryption:Keys:primary"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            }

            services.AddSecrets(configuration, secrets =>
            {
                switch (configuration["Secrets:Provider"])
                {
                    case "EntityFramework":
                        secrets.WithEntityFramework<ContractContext>(ef => ef.WithEncryption(true)).AllowSecretOperations();
                        break;
                    case "AzureKeyVault":
                        secrets.WithAzureKeyVault(client);
                        break;
                }
            });
            using var app = services.BuildServiceProvider();
            var sut = app.GetRequiredService<ISecretProvider>();
            var strings = app.GetRequiredService<ISecretEncryptionService>();
            if (sql)
            {
                var admin = app.GetRequiredService<ISecretService>();
                (await admin.SetAsync("api", environment)).IsSuccess.ShouldBeTrue();
                (await admin.SetAsync("binary", System.Text.Encoding.UTF8.GetBytes(environment))).IsSuccess.ShouldBeTrue();
                var encrypted = await strings.EncryptAsync(Value, Purpose);
                (await strings.DecryptAsync(encrypted.Value, Purpose)).Value.ShouldBe(Value);
                calls.ShouldBe(0);
            }
            else
            {
                app.GetService<EntityFrameworkSecretsProvider<ContractContext>>().ShouldBeNull();
                SecretFailure.Code(await strings.EncryptAsync(Value, Purpose)).ShouldBe("SecretUnsupported");
                calls.ShouldBe(0);
                SecretFailure.Code(await sut.GetAsync("denied")).ShouldBe("SecretDenied");
            }

            (await sut.GetAsync("api")).Value.Reveal().ShouldBe(environment);
            (await sut.GetBinaryAsync("binary")).Value.Reveal().ShouldBe(System.Text.Encoding.UTF8.GetBytes(environment));
        }

        calls.ShouldBe(3);
    }

    /// <summary>Exercises a dedicated, pre-migrated Azure SQL database with managed identity when explicitly configured.</summary>
    /// <example><code>dotnet test --filter Category=AzureSqlLive</code></example>
    [SkippableFact]
    [Trait("Category", "AzureSqlLive")]
    public async Task EncryptAsync_AzureSql_UsesIsolatedDatabase()
    {
        var server = Environment.GetEnvironmentVariable("BDK_TEST_AZURE_SQL_SERVER");
        var database = Environment.GetEnvironmentVariable("BDK_TEST_AZURE_SQL_DATABASE");
        Skip.If(string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(database), "Dedicated Azure SQL deployment unavailable.");

        var source = new SqlConnectionStringBuilder
        {
            DataSource = server, InitialCatalog = database, Encrypt = true, TrustServerCertificate = false,
            Authentication = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity
        };
        var registration = Sql(source);
        using var certificate = Issue();
        using var host = Open(registration, certificate);
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ContractContext>();
        (await db.SecretEncryptionKeys.AnyAsync()).ShouldBeFalse();
        (await db.SecretNames.AnyAsync()).ShouldBeFalse();
        var sut = host.GetRequiredService<ISecretEncryptionService>();
        var encrypted = await sut.EncryptAsync(Value, Purpose);
        encrypted.IsSuccess.ShouldBeTrue();
        var wrapper = await ReadKeyAsync(host);
        wrapper.Fingerprint.ShouldBe(CertificateKeyWrapper.Fingerprint(certificate));
        try
        {
            using var fresh = Open(registration, certificate);
            (await fresh.GetRequiredService<ISecretEncryptionService>().DecryptAsync(encrypted.Value, Purpose)).Value.ShouldBe(Value);
        }
        finally
        {
            await db.SecretEncryptionKeys.Where(x => x.KeyId == wrapper.KeyId && x.Revision == wrapper.Revision)
                .ExecuteDeleteAsync();
        }

        using var raw = Open(registration, ef => ef.WithEncryption(true, "primary",
            new Dictionary<string, byte[]> { ["primary"] = RandomNumberGenerator.GetBytes(32) }));
        var strings = raw.GetRequiredService<ISecretEncryptionService>();
        (await strings.DecryptAsync((await strings.EncryptAsync(Value, Purpose)).Value, Purpose)).Value.ShouldBe(Value);
    }

    private static Action<IServiceCollection> Sql(SqlConnectionStringBuilder source) =>
        services => services.AddDbContext<ContractContext>(options => options.UseSqlServer(source.ConnectionString));

    private static async Task ExecuteAsync(SqlConnectionStringBuilder source, string sql)
    {
        await using var connection = new SqlConnection(source.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }
}
