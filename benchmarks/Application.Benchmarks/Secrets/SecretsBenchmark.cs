// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Benchmarks.Secrets;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;

/// <summary>Identifies how the managed store protects the benchmark payloads.</summary>
/// <example><code>var mode = SecretsProtection.Certificate;</code></example>
public enum SecretsProtection
{
    /// <summary>Stores disposable development values without encryption.</summary>
    Plaintext,

    /// <summary>Supplies a random 256-bit master key to the host.</summary>
    MasterKey,

    /// <summary>Wraps the generated store key with a named RSA certificate.</summary>
    Certificate
}

/// <summary>Creates an isolated EF Core Secrets store for each BenchmarkDotNet case.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*Secrets.*'</code></example>
public abstract class SecretsBenchmark
{
    protected const int VersionLimit = 5;
    private const string CertificateName = "benchmark-wrapper";
    private X509Certificate2 certificate;
    private SqliteConnection sqlite;
    private MsSqlContainer sqlServer;
    private ServiceProvider services;

    /// <summary>Gets the selected engine so that every report identifies the database under test.</summary>
    /// <example><code>var engines = benchmark.Databases;</code></example>
    public IEnumerable<string> Databases => [Environment.GetEnvironmentVariable("BDK_SECRETS_BENCH_DATABASE") ?? "SQLite"];

    /// <summary>Gets or sets the database used by this case.</summary>
    /// <example><code>benchmark.Database = "SqlServer";</code></example>
    [ParamsSource(nameof(Databases))]
    public string Database { get; set; }

    /// <summary>Disposes the host, ephemeral certificate and private database after measurement.</summary>
    /// <example><code>await benchmark.CleanupAsync();</code></example>
    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        try
        {
            if (this.services != null)
            {
                await this.services.DisposeAsync();
            }
        }
        finally
        {
            this.certificate?.Dispose();
            if (this.sqlite != null)
            {
                await this.sqlite.DisposeAsync();
            }

            if (this.sqlServer != null)
            {
                await this.sqlServer.DisposeAsync();
            }
        }
    }

    protected static T Require<T>(Result<T> result) =>
        result.IsSuccess ? result.Value : throw new InvalidOperationException(SecretFailure.Code(result));

    protected T Resolve<T>() where T : class => this.services.GetRequiredService<T>();

    protected async Task OpenAsync(SecretsProtection protection, bool cache = false)
    {
        var registrations = new ServiceCollection();
        switch (this.Database)
        {
            case "SQLite":
                this.sqlite = new SqliteConnection("Data Source=:memory:");
                await this.sqlite.OpenAsync();
                registrations.AddDbContext<SecretsContext>(db => db.UseSqlite(this.sqlite));
                break;
            case "SqlServer":
                this.sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
                await this.sqlServer.StartAsync();
                var connection = new SqlConnectionStringBuilder(this.sqlServer.GetConnectionString())
                {
                    InitialCatalog = "secrets_benchmarks"
                };
                registrations.AddDbContext<SecretsContext>(db => db.UseSqlServer(connection.ConnectionString));
                break;
            default:
                throw new InvalidOperationException("Set BDK_SECRETS_BENCH_DATABASE to SQLite or SqlServer.");
        }

        if (protection == SecretsProtection.Certificate)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=benchmark.example.org", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, true));
            this.certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            registrations.AddCertificates(c => c.Add(CertificateName, b => b.FromCertificate(this.certificate)));
        }

        registrations.AddSecrets(s => s
            .WithEntityFramework<SecretsContext>(ef =>
            {
                ef.WithVersionLimit(VersionLimit);
                switch (protection)
                {
                    case SecretsProtection.Plaintext:
                        ef.WithEncryption(false);
                        break;
                    case SecretsProtection.MasterKey:
                        ef.WithEncryption(true, "active", new Dictionary<string, byte[]> { ["active"] = RandomNumberGenerator.GetBytes(32) });
                        break;
                    case SecretsProtection.Certificate:
                        ef.WithEncryptionCertificate(CertificateName);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(protection));
                }
            })
            .WithCache(c => c.Enabled(cache).WithLifetime(TimeSpan.FromHours(1)))
            .AllowSecretOperations());
        this.services = registrations.BuildServiceProvider(validateScopes: true);
        await using var scope = this.services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<SecretsContext>();
        await context.Database.EnsureCreatedAsync();

        var status = this.Resolve<SecretStatusProvider>().GetStatus();
        if (status.ConfigurationError || status.CacheEnabled != cache ||
            this.Resolve<ManagedSecretStore>().Encryption.Enabled != (protection != SecretsProtection.Plaintext) ||
            status.EncryptionCertificate != (protection == SecretsProtection.Certificate ? CertificateName : null))
        {
            throw new InvalidOperationException("The selected Secrets settings did not take effect.");
        }
    }

    /// <summary>Exposes the three production entity mappings in the disposable benchmark database.</summary>
    /// <example><code>await using var db = new SecretsContext(options);</code></example>
    public sealed class SecretsContext(DbContextOptions<SecretsContext> options) : DbContext(options), ISecretsContext
    {
        /// <inheritdoc />
        /// <example><code>var names = db.SecretNames;</code></example>
        public DbSet<SecretNameEntity> SecretNames => this.Set<SecretNameEntity>();

        /// <inheritdoc />
        /// <example><code>var versions = db.SecretVersions;</code></example>
        public DbSet<SecretVersionEntity> SecretVersions => this.Set<SecretVersionEntity>();

        /// <inheritdoc />
        /// <example><code>var wrappers = db.SecretEncryptionKeys;</code></example>
        public DbSet<SecretEncryptionKeyEntity> SecretEncryptionKeys => this.Set<SecretEncryptionKeyEntity>();
    }
}
