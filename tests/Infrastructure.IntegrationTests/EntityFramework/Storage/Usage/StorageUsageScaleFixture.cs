// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

// Identifiers below come only from the trusted EF model and are quoted for the selected engine.
#pragma warning disable EF1003

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Application.Storage;
using Infrastructure.EntityFramework;
using Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using static StorageUsageProofScope;

/// <summary>Seeds reproducible current-format storage metadata using existing native bulk strategies.</summary>
/// <example><code>await StorageUsageScaleFixture.SeedAsync(proof, 1000000, false);</code></example>
public static class StorageUsageScaleFixture
{
    private static readonly ConditionalWeakTable<IModel, ConcurrentDictionary<Type, object>> BulkMappings = new();

    /// <summary>Gets the deterministic fixture seed.</summary>
    /// <example><code>var seed = StorageUsageScaleFixture.Seed;</code></example>
    public const int Seed = 20261210;

    /// <summary>Gets the eight physical document namespaces used for scale estimates.</summary>
    /// <example><code>var type = StorageUsageScaleFixture.Types[0];</code></example>
    public static IReadOnlyList<string> Types { get; } = new[] { typeof(ScaleDocument0), typeof(ScaleDocument1), typeof(ScaleDocument2), typeof(ScaleDocument3), typeof(ScaleDocument4), typeof(ScaleDocument5), typeof(ScaleDocument6), typeof(ScaleDocument7) }.Select(type => DocumentTypeIdentity.For(type).Value).ToArray();

    /// <summary>Gets a deterministic regular or rare container with an optional long-name layout.</summary>
    /// <example><code>var container = StorageUsageScaleFixture.Container(42, false);</code></example>
    public static string Container(int index, bool heavy) => (index < 1100 ? "rare-" + index : "regular-" + index % 128).PadRight(heavy ? 256 : 16, 'a');

    /// <summary>Seeds both item tables, chunks, Dimensions, original lengths, and transformed content.</summary>
    /// <example><code>await StorageUsageScaleFixture.SeedAsync(proof, 10000, false);</code></example>
    public static async Task SeedAsync(StorageUsageProofScope proof, int count, bool heavy)
    {
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        if (proof.Engine == "sqlserver") await context.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;");
        var quote = proof.Engine == "postgres" ? new Func<string, string>(Infrastructure.EntityFramework.Storage.PostgresStorageUsageReader.Quote) : Infrastructure.EntityFramework.Storage.SqlServerStorageUsageReader.Quote;
        string Table<T>() => quote("usage_proof") + "." + quote(context.Model.FindEntityType(typeof(T)).GetTableName());
        foreach (var table in new[] { Table<StorageBlobDimension>(), Table<StorageDocumentDimension>(), Table<StorageBlobChunk>(), Table<StorageBlob>(), Table<StorageDocument>(), Table<StorageBlobDimensionName>(), Table<StorageDocumentDimensionName>() })
        {
            await context.Database.ExecuteSqlRawAsync("DELETE FROM " + table);
        }

        var names = Enumerable.Range(0, 5).Select(index => "Key" + index).ToArray();
        var typeHashes = Types.ToDictionary(type => type, HashHelper.ComputeSha256);
        var typeDigests = Types.ToDictionary(type => type, Digest);
        var nameDigests = names.ToDictionary(name => name, name => Digest(name.ToUpperInvariant()));
        var containers = Enumerable.Range(0, 1228).Select(index => Container(index, heavy)).ToArray();
        var containerHashes = containers.ToDictionary(container => container, HashHelper.ComputeSha256);
        var containerDigests = containers.ToDictionary(container => container, Digest);
        var partitionHash = HashHelper.ComputeSha256("archive");
        var docNames = new Dictionary<(string Scope, string Name), long>();
        var blobNames = new Dictionary<(string Scope, string Name), long>();
        foreach (var type in Types)
        {
            foreach (var name in names)
            {
                var row = new StorageDocumentDimensionName { Scope = type, Name = name, ScopeHash = typeDigests[type], NameHash = nameDigests[name] };
                context.Add(row);
            }
        }

        foreach (var container in containers)
        {
            foreach (var name in names) context.Add(new StorageBlobDimensionName { Scope = container, Name = name, ScopeHash = containerDigests[container], NameHash = nameDigests[name] });
        }

        await context.SaveChangesAsync();
        foreach (var row in context.Set<StorageDocumentDimensionName>()) docNames[(row.Scope, row.Name)] = row.Id;
        foreach (var row in context.Set<StorageBlobDimensionName>()) blobNames[(row.Scope, row.Name)] = row.Id;
        context.ChangeTracker.Clear();
        var dimensions = new Dictionary<string, object> { ["Key0"] = 1, ["Key1"] = 2, ["Key2"] = 3, ["Key3"] = 4, ["Key4"] = 5 };
        var docDimensions = DocumentDimensions.Create(dimensions).Value;
        var blobDimensions = BlobDimensions.Create(dimensions).Value;
        var docJson = DocumentDimensionValues.Serialize(docDimensions);
        var blobJson = BlobDimensionValues.Serialize(blobDimensions);
        var properties = heavy ? Enumerable.Range(0, 16).ToDictionary(index => "Field" + index, _ => (object)new string('x', 64)) : new Dictionary<string, object>();
        var random = new Random(Seed);
        var templates = new Dictionary<(int Size, bool Compressible), StoredDocument>();
        var blobTemplates = new Dictionary<(int Size, bool Compressible), (StoredBlobInfo Info, byte[] Content)>();
        foreach (var size in new[] { 128, 1024, 8192, 65536 })
        {
            foreach (var repeated in new[] { false, true })
            {
                var body = repeated ? new string('a', size) : new string(Enumerable.Range(0, size).Select(_ => (char)random.Next(32, 127)).ToArray());
                var memory = new InMemoryDocumentStoreProvider();
                var client = new DocumentStoreClient<UsageDocument>(memory, transforms: heavy ? [] : [new CompressionDocumentPayloadTransform()]);
                var written = await client.UpsertAsync(new("template", "row"), new() { Text = body });
                written.IsSuccess.ShouldBeTrue();
                templates[(size, repeated)] = (await memory.GetAsync(DocumentTypeIdentity.For<UsageDocument>(), new("template", "row"), DateTimeOffset.UtcNow)).Value;
                var blobMemory = new InMemoryBlobStoreProvider();
                IBlobStoreClient blobClient = new BlobStoreClient("scale", blobMemory);
                if (!heavy) blobClient = new CompressionBlobStoreClientBehavior(blobClient);
                using var bodyStream = new MemoryStream(Encoding.UTF8.GetBytes(body));
                (await blobClient.UploadAsync(new() { Key = new("template", "row"), Content = bodyStream })).IsSuccess.ShouldBeTrue();
                var rawBlob = (await blobMemory.DownloadAsync(new("template", "row"))).Value;
                await using (rawBlob.Content)
                {
                    using var bytes = new MemoryStream();
                    await rawBlob.Content.CopyToAsync(bytes);
                    blobTemplates[(size, repeated)] = (rawBlob.Info, bytes.ToArray());
                }
            }
        }

        await context.Database.OpenConnectionAsync();
        for (var offset = 0; offset < count; offset += 2000)
        {
            var documents = new List<StorageDocument>(2000);
            var blobs = new List<StorageBlob>(2000);
            var chunks = new List<StorageBlobChunk>(2000);
            var documentValues = new List<StorageDocumentDimension>(2500);
            var blobValues = new List<StorageBlobDimension>(2500);
            for (var index = offset; index < Math.Min(offset + 2000, count); index++)
            {
                var percentile = index % 100;
                var size = heavy ? 1024 : percentile < 70 ? 128 : percentile < 90 ? 1024 : percentile < 99 ? 8192 : 65536;
                var template = templates[(size, (index / 100) % 2 == 0)];
                var blobTemplate = blobTemplates[(size, (index / 100) % 2 == 0)];
                var type = Types[index % 8];
                var container = containers[index < 1100 ? index : 1100 + (index - 1100) % 128];
                var key = "item-" + index;
                var keyHash = HashHelper.ComputeSha256(key);
                var expires = index % 10 == 0 ? DateTimeOffset.UtcNow.AddDays(-1) : (DateTimeOffset?)null;
                var document = new StorageDocument { Type = type, TypeHash = typeHashes[type], PartitionKey = "archive", PartitionKeyHash = partitionHash, RowKey = key, RowKeyHash = keyHash, Content = template.Content, ContentLength = template.ContentLength, StoredContentLength = template.StoredContentLength, ContentHash = template.ContentHash, StoredContentHash = template.StoredContentHash, TransformMetadata = template.TransformMetadata.ToDictionary(value => value.Key, value => value.Value), Properties = properties, ExpiresAtUnixMilliseconds = expires?.ToUnixTimeMilliseconds(), DimensionsJson = index % 4 == 0 ? docJson : null };
                documents.Add(document);
                var blob = new StorageBlob { Container = container, ContainerHash = containerHashes[container], Name = key, NameHash = keyHash, OriginalLength = blobTemplate.Info.OriginalLength, Length = blobTemplate.Info.Length, ContentHash = blobTemplate.Info.ContentHash, TransformMetadata = blobTemplate.Info.TransformMetadata.ToDictionary(value => value.Key, value => value.Value), ContentTypeMimeType = "application/octet-stream", ETag = Guid.NewGuid().ToString("N"), ExpiresAt = expires, Properties = properties, DimensionsJson = index % 4 == 0 ? blobJson : null };
                blobs.Add(blob);
                // The complete persisted blob payload lives in its chunk table, as with ordinary EF writes.
                chunks.Add(new() { BlobId = blob.Id, Index = 0, Content = blobTemplate.Content, Length = blobTemplate.Content.Length });
                if (index % 4 != 0) continue;
                foreach (var name in names)
                {
                    documentValues.Add(new() { DocumentId = document.Id, NameId = docNames[(type, name)], ValueType = DocumentDimensionValueType.Integer, IntegralValue = (int)dimensions[name] });
                    blobValues.Add(new() { BlobId = blob.Id, NameId = blobNames[(container, name)], ValueType = BlobDimensionValueType.Integer, IntegralValue = (int)dimensions[name] });
                }
            }

            await using var transaction = await context.Database.BeginTransactionAsync();
            await InsertAsync(context, documents, proof.Engine);
            await InsertAsync(context, blobs, proof.Engine);
            await InsertAsync(context, chunks, proof.Engine);
            await InsertAsync(context, documentValues, proof.Engine);
            await InsertAsync(context, blobValues, proof.Engine);
            await transaction.CommitAsync();
        }

        if (proof.Engine == "postgres") await context.Database.ExecuteSqlRawAsync("ANALYZE");
        else foreach (var table in new[] { Table<StorageDocument>(), Table<StorageBlob>(), Table<StorageBlobChunk>(), Table<StorageDocumentDimension>(), Table<StorageBlobDimension>() }) await context.Database.ExecuteSqlRawAsync("UPDATE STATISTICS " + table);
    }

    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    /// <summary>Inserts bounded fixture batches through the existing native provider strategy.</summary>
    /// <example><code>await StorageUsageScaleFixture.InsertAsync(context, rows, engine);</code></example>
    public static async Task InsertAsync<T>(UsageContext context, IReadOnlyList<T> rows, string engine) where T : class
    {
        if (rows.Count == 0) return;
        var mappings = BulkMappings.GetValue(context.Model, static _ => new());
        if (!mappings.TryGetValue(typeof(T), out var mapping)) mapping = mappings.GetOrAdd(typeof(T), CreateMapping<T>(context.Model));
        var (entity, table, columns) = ((IEntityType Entity, StoreObjectIdentifier Table, EntityBulkInsertColumn<T>[] Columns))mapping;
        var batch = new EntityBulkInsertBatch<T>(entity, table.Schema, table.Name, rows, columns, new() { BatchSize = 2000, CommandTimeout = 120, KeepGeneratedIdentityValues = true });
        IEntityBulkInsertProvider strategy = engine == "postgres" ? new PostgresEntityBulkInsertProvider() : new SqlServerEntityBulkInsertProvider(null);
        (await strategy.InsertAsync(context, batch)).ShouldBe(rows.Count);
    }

    private static (IEntityType Entity, StoreObjectIdentifier Table, EntityBulkInsertColumn<T>[] Columns) CreateMapping<T>(IModel model) where T : class
    {
        var entity = model.FindEntityType(typeof(T));
        var table = StoreObjectIdentifier.Table(entity.GetTableName(), entity.GetSchema());
        var columns = entity.GetProperties().Where(property => property.PropertyInfo is not null).Select(property =>
        {
            var converter = property.GetRelationalTypeMapping().Converter;
            var providerType = converter?.ProviderClrType ?? property.ClrType;
            var parameter = Expression.Parameter(typeof(T), "row");
            var getValue = Expression.Lambda<Func<T, object>>(Expression.Convert(Expression.Property(parameter, property.PropertyInfo), typeof(object)), parameter).Compile();
            return new EntityBulkInsertColumn<T>(property, property.GetColumnName(table), Nullable.GetUnderlyingType(providerType) ?? providerType, property.ValueGenerated, row =>
            {
                var value = getValue(row);
                return converter is null ? value : converter.ConvertToProvider(value);
            });
        }).ToArray();
        return (entity, table, columns);
    }
}
