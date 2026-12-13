// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using Application.Storage;
using Infrastructure.EntityFramework;
using Infrastructure.EntityFramework.Storage;
using Infrastructure.EntityFramework.Metrics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

/// <summary>Owns fresh isolated storage databases for relational usage proofs.</summary>
/// <example><code>await using var proof = await StorageUsageProofScope.CreateAsync("postgres");</code></example>
public sealed class StorageUsageProofScope : IAsyncDisposable
{
    private PostgreSqlContainer postgres;
    private MsSqlContainer sqlServer;
    private SqliteConnection sqlite;
    private IReadOnlyList<ServiceDescriptor> registrations;

    /// <summary>Gets the test service provider.</summary>
    /// <example><code>var providers = proof.Services.GetServices&lt;IStorageUsageProvider&gt;();</code></example>
    public ServiceProvider Services { get; private set; }

    /// <summary>Gets the selected engine.</summary>
    /// <example><code>var engine = proof.Engine;</code></example>
    public string Engine { get; private set; }

    /// <summary>Gets the server version recorded by the live driver.</summary>
    /// <example><code>var version = proof.EngineVersion;</code></example>
    public string EngineVersion { get; private set; }

    /// <summary>Starts an engine and creates the current schema using custom table mappings.</summary>
    /// <example><code>await using var proof = await StorageUsageProofScope.CreateAsync("sqlserver");</code></example>
    public static async Task<StorageUsageProofScope> CreateAsync(string engine, bool scale = false, bool files = false, bool metrics = false, bool fastRenewal = false)
    {
        var proof = new StorageUsageProofScope { Engine = engine };

        try
        {
            if (engine == "postgres") { proof.postgres = new PostgreSqlBuilder("postgres:16-alpine").WithDatabase("storage_usage").Build(); await proof.postgres.StartAsync(); }
            else if (engine == "sqlserver") { proof.sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build(); await proof.sqlServer.StartAsync(); }
            else { proof.sqlite = new("Data Source=:memory:"); await proof.sqlite.OpenAsync(); }

            var services = new ServiceCollection();
            services.AddLogging();
            if (metrics) MetricsServiceCollectionExtensions.AddMetrics(services, options => options
                .WithStorage(configure: storage => storage.ResourceRenewInterval(fastRenewal ? TimeSpan.FromMilliseconds(1) : TimeSpan.FromSeconds(10)))
                .WithEntityFramework<UsageContext>());
            services.AddSingleton<IContinuationTokenProtector>(new HmacContinuationTokenProtector(new byte[32]));
            services.AddDbContext<UsageContext>((provider, options) =>
            {
                var applicationName = provider.GetService<NodeConnection>()?.ApplicationName;
                if (proof.postgres is not null)
                {
                    var connection = new Npgsql.NpgsqlConnectionStringBuilder(proof.postgres.GetConnectionString());
                    if (applicationName is not null) connection.ApplicationName = applicationName;
                    options.UseNpgsql(connection.ConnectionString);
                }
                else if (proof.sqlServer is not null)
                {
                    var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(proof.sqlServer.GetConnectionString()) { InitialCatalog = "storage_usage" };
                    if (applicationName is not null) connection.ApplicationName = applicationName;
                    options.UseSqlServer(connection.ConnectionString);
                }
                else options.UseSqlite(proof.sqlite);
            });
            if (files)
            {
                services.AddFileStorage(factory =>
                {
                    factory.RegisterProvider("archive", provider => provider.UseEntityFramework<UsageContext>("invoices").WithLifetime(ServiceLifetime.Singleton));
                    factory.RegisterProvider("archive-alias", provider => provider.UseEntityFramework<UsageContext>("invoices").WithLifetime(ServiceLifetime.Singleton));
                    factory.RegisterProvider("media", provider => provider.UseEntityFramework<UsageContext>("media").WithLifetime(ServiceLifetime.Singleton));
                });
            }
            else services.AddBlobStorage().WithEntityFrameworkClient<UsageContext>("archive").WithEntityFrameworkClient<UsageContext>("archive-alias");
            if (!files && !scale) services.AddDocumentStorage().WithEntityFrameworkClient<UsageDocument, UsageContext>().WithEntityFrameworkClient<UsageDocument, UsageContext>(name: "alias", isDefault: false);
            else if (!files) services.AddDocumentStorage().WithEntityFrameworkClient<ScaleDocument0, UsageContext>().WithEntityFrameworkClient<ScaleDocument1, UsageContext>().WithEntityFrameworkClient<ScaleDocument2, UsageContext>().WithEntityFrameworkClient<ScaleDocument3, UsageContext>().WithEntityFrameworkClient<ScaleDocument4, UsageContext>().WithEntityFrameworkClient<ScaleDocument5, UsageContext>().WithEntityFrameworkClient<ScaleDocument6, UsageContext>().WithEntityFrameworkClient<ScaleDocument7, UsageContext>();
            proof.registrations = services.ToArray();
            proof.Services = services.BuildServiceProvider();
            await using var scope = proof.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
            await context.Database.EnsureCreatedAsync();
            if (engine == "sqlserver") await context.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;");
            if (engine != "sqlite") await context.Database.OpenConnectionAsync();
            proof.EngineVersion = context.Database.GetDbConnection().ServerVersion;
            if (engine != "sqlite") await context.Database.CloseConnectionAsync();
            return proof;
        }
        catch { await proof.DisposeAsync(); throw; }
    }

    /// <summary>Creates an independent process descriptor, controls, collectors, and scoped contexts against this fixture's database.</summary>
    /// <param name="nodeId">The independent logical node identity.</param>
    /// <param name="applicationName">An optional connection label for attributing this node's database work.</param>
    /// <param name="configureServices">Optional test-only registrations applied before building the node.</param>
    /// <example><code>await using var node = proof.CreateNode("usage_a");</code></example>
    public ServiceProvider CreateNode(string nodeId, string applicationName = null, Action<IServiceCollection> configureServices = null)
    {
        IServiceCollection services = new ServiceCollection();
        foreach (var registration in this.registrations) services.Add(registration);
        services.RemoveAll<INodeIdentityProvider>();
        services.AddSingleton<INodeIdentityProvider>(new FixedIdentity(new NodeIdentityProvider().GetCurrent() with { NodeId = nodeId, RunId = Guid.NewGuid() }));
        if (applicationName is not null) services.AddSingleton(new NodeConnection(applicationName));
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    /// <summary>Labels only contexts resolved from an independent test node.</summary>
    /// <param name="ApplicationName">The database driver application name.</param>
    /// <example><code>var connection = new NodeConnection("BDK.StorageUsage.Proof.Publisher");</code></example>
    private sealed record NodeConnection(string ApplicationName);

    private sealed class FixedIdentity(NodeRun node) : INodeIdentityProvider
    {
        public NodeRun GetCurrent() => node;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (this.Services is not null) await this.Services.DisposeAsync();
        if (this.sqlite is not null) await this.sqlite.DisposeAsync();
        if (this.postgres is not null) await this.postgres.DisposeAsync();
        if (this.sqlServer is not null) await this.sqlServer.DisposeAsync();
    }

    /// <summary>Defines a fictional serialized payload for the tests.</summary>
    /// <example><code>var document = new UsageDocument { Text = "archive" };</code></example>
    public class UsageDocument
    {
        /// <summary>Gets or sets the sample content.</summary>
        /// <example><code>document.Text = "archive";</code></example>
        public string Text { get; set; }
    }

    /// <summary>Defines registered scale document type 0.</summary>
    /// <example><code>var value = new ScaleDocument0();</code></example>
    public sealed class ScaleDocument0 : UsageDocument;

    /// <summary>Defines registered scale document type 1.</summary>
    /// <example><code>var value = new ScaleDocument1();</code></example>
    public sealed class ScaleDocument1 : UsageDocument;

    /// <summary>Defines registered scale document type 2.</summary>
    /// <example><code>var value = new ScaleDocument2();</code></example>
    public sealed class ScaleDocument2 : UsageDocument;

    /// <summary>Defines registered scale document type 3.</summary>
    /// <example><code>var value = new ScaleDocument3();</code></example>
    public sealed class ScaleDocument3 : UsageDocument;

    /// <summary>Defines registered scale document type 4.</summary>
    /// <example><code>var value = new ScaleDocument4();</code></example>
    public sealed class ScaleDocument4 : UsageDocument;

    /// <summary>Defines registered scale document type 5.</summary>
    /// <example><code>var value = new ScaleDocument5();</code></example>
    public sealed class ScaleDocument5 : UsageDocument;

    /// <summary>Defines registered scale document type 6.</summary>
    /// <example><code>var value = new ScaleDocument6();</code></example>
    public sealed class ScaleDocument6 : UsageDocument;

    /// <summary>Defines registered scale document type 7.</summary>
    /// <example><code>var value = new ScaleDocument7();</code></example>
    public sealed class ScaleDocument7 : UsageDocument;

    /// <summary>Maps document, blob, and file storage to custom schemas and relation names.</summary>
    /// <example><code>var context = services.GetRequiredService&lt;UsageContext&gt;();</code></example>
    public sealed class UsageContext(DbContextOptions<UsageContext> options) : DbContext(options), IBlobStoreContext, IDocumentStoreContext, IFileStorageContext, IMetricsDbContext
    {
        /// <inheritdoc />
        public DbSet<MetricsRecordEntity> MetricsRecords { get; set; }

        /// <inheritdoc />
        public DbSet<MetricsStateEntity> MetricsState { get; set; }

        /// <inheritdoc />
        public DbSet<FileStorageFileEntity> StorageFiles { get; set; }

        /// <inheritdoc />
        public DbSet<FileStorageFileContentEntity> StorageFileContents { get; set; }

        /// <inheritdoc />
        public DbSet<FileStorageDirectoryEntity> StorageDirectories { get; set; }

        /// <inheritdoc />
        public DbSet<StorageBlob> StorageBlobs { get; set; }

        /// <inheritdoc />
        public DbSet<StorageBlobChunk> StorageBlobChunks { get; set; }

        /// <inheritdoc />
        public DbSet<StorageDocument> StorageDocuments { get; set; }

        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var schema = this.Database.IsSqlite() ? null : "usage_proof";
            builder.Entity<FileStorageFileEntity>().ToTable("Files", schema);
            builder.Entity<FileStorageFileContentEntity>().ToTable("FileContents", schema);
            builder.Entity<FileStorageDirectoryEntity>().ToTable("Directories", schema);
            builder.Entity<FileEventEntity>().ToTable("MonitoringEvents", schema);
            builder.Entity<StorageDocument>().ToTable("Documents", schema);
            builder.Entity<StorageDocumentDimension>().ToTable("DocumentDimensions", schema);
            builder.Entity<StorageDocumentDimensionName>().ToTable("DocumentNames", schema);
            builder.Entity<StorageBlob>().ToTable("Blobs", schema);
            builder.Entity<StorageBlobChunk>().ToTable("Chunks", schema);
            builder.Entity<StorageBlobDimension>().ToTable("BlobDimensions", schema);
            builder.Entity<StorageBlobDimensionName>().ToTable("BlobNames", schema);
        }
    }
}
