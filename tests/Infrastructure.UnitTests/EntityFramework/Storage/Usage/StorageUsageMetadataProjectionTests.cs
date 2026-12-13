// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Storage;

using System.Data.Common;
using Application.Storage;
using Infrastructure.EntityFramework;
using Infrastructure.EntityFramework.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies that metadata updates preserve sizes without reading document payloads.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageMetadataProjectionTests</code></example>
public sealed class StorageUsageMetadataProjectionTests
{
    /// <summary>Verifies document metadata update reads scalar sizes without payload or envelope.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DocumentMetadataUpdate_ReadsScalarSizesWithoutPayloadOrEnvelope</code></example>
    [Fact]
    public async Task DocumentMetadataUpdate_ReadsScalarSizesWithoutPayloadOrEnvelope()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var commands = new MetadataCommands();
        var collection = new ServiceCollection();
        collection.AddDbContext<MetadataContext>(options => options.UseSqlite(connection).AddInterceptors(commands));
        await using var services = collection.BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope()) await scope.ServiceProvider.GetRequiredService<MetadataContext>().Database.EnsureCreatedAsync();
        var provider = new EntityFrameworkDocumentStoreProvider<MetadataContext>(services.GetRequiredService<IServiceScopeFactory>());
        var sut = new DocumentStoreClient<MetadataDocument>(provider, transforms: [new CompressionDocumentPayloadTransform()]);
        var write = await sut.UpsertAsync(new("archive", "invoice"), new() { Text = new string('a', 8192) });
        write.IsSuccess.ShouldBeTrue();
        commands.Sql.Clear();
        var update = await sut.UpdatePropertiesAsync(new(new("archive", "invoice")) { Properties = new() { ["label"] = "changed" }, Expiration = ExpirationChange.At(DateTimeOffset.UtcNow.AddDays(1)) });
        update.IsSuccess.ShouldBeTrue(string.Join(";", update.Errors.Select(error => error.Message)));
        update.Value.ContentLength.ShouldBe(write.Value.ContentLength);
        update.Value.StoredContentLength.ShouldBe(write.Value.StoredContentLength);
        commands.Sql.ShouldNotBeEmpty();
        foreach (var sql in commands.Sql) { sql.ShouldNotContain("\"Content\""); sql.ShouldNotContain("\"TransformMetadata\""); }

        commands.Sql.ShouldContain(sql => sql.Contains("ContentLength") && sql.Contains("StoredContentLength"));
    }

    /// <summary>Supplies fictional serialized content for metadata projection checks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MetadataDocument</code></example>
    public sealed class MetadataDocument
    {
        /// <summary>Gets or sets the fictional serialized content.</summary>
        /// <example><code>document.Text = "invoice";</code></example>
        public string Text { get; set; }
    }

    /// <summary>Maps an isolated relational document store for projection checks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MetadataContext</code></example>
    public sealed class MetadataContext(DbContextOptions<MetadataContext> options) : DbContext(options), IDocumentStoreContext
    {
        /// <inheritdoc />
        public DbSet<StorageDocument> StorageDocuments { get; set; }
    }

    /// <summary>Records executed SQL to verify metadata-only projections.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MetadataCommands</code></example>
    public sealed class MetadataCommands : DbCommandInterceptor
    {
        /// <summary>Gets captured SQL statements for metadata projection checks.</summary>
        /// <example><code>var statements = commands.Sql;</code></example>
        public List<string> Sql { get; } = [];

        /// <inheritdoc />
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            this.Sql.Add(command.CommandText);
            return new(result);
        }
    }
}
