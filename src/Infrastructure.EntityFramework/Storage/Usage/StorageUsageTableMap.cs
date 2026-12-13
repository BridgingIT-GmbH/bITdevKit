// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using Application.Storage;
using Microsoft.EntityFrameworkCore.Metadata;

/// <summary>Resolves feature-owned relations and scalar sampling columns from the EF model.</summary>
/// <example><code>var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Documents);</code></example>
public sealed record StorageUsageTableMap
{
    /// <summary>Gets the distinct data relations, including blob chunks and file contents.</summary>
    /// <example><code>var tables = map.DataTables;</code></example>
    public IReadOnlyList<StorageUsageRelation> DataTables { get; init; } = [];

    /// <summary>Gets the secondary relations: Dimensions and names for documents/blobs, or directories for files.</summary>
    /// <example><code>var tables = map.DimensionTables;</code></example>
    public IReadOnlyList<StorageUsageRelation> DimensionTables { get; init; } = [];

    /// <summary>Gets the primary item relation.</summary>
    /// <example><code>var table = map.Items;</code></example>
    public StorageUsageRelation Items { get; init; }

    /// <summary>Gets the mapped File Storage directory location column.</summary>
    /// <example><code>var column = map.DirectoryScopeColumn;</code></example>
    public string DirectoryScopeColumn { get; init; }

    /// <summary>Gets the mapped scope column.</summary>
    /// <example><code>var column = map.ScopeColumn;</code></example>
    public string ScopeColumn { get; init; }

    /// <summary>Gets the mapped original-byte column.</summary>
    /// <example><code>var column = map.OriginalColumn;</code></example>
    public string OriginalColumn { get; init; }

    /// <summary>Gets the mapped stored-byte column.</summary>
    /// <example><code>var column = map.StoredColumn;</code></example>
    public string StoredColumn { get; init; }

    /// <summary>Resolves trusted relational mappings, rejecting incomplete or shared feature layouts.</summary>
    /// <example><code>var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Blobs);</code></example>
    public static StorageUsageTableMap Create(IModel model, StorageUsageFeature feature)
    {
        var files = feature == StorageUsageFeature.Files;
        var blobs = feature == StorageUsageFeature.Blobs;
        var item = model.FindEntityType(files ? typeof(FileStorageFileEntity) : blobs ? typeof(StorageBlob) : typeof(StorageDocument)) ?? throw new InvalidOperationException("Usage item mapping is missing.");
        StorageUsageRelation Relation(Type type)
        {
            var entity = model.FindEntityType(type) ?? throw new InvalidOperationException("Usage relation mapping is missing.");
            return new(entity.GetSchema(), entity.GetTableName() ?? throw new InvalidOperationException("Usage requires table mapping."));
        }

        var items = Relation(item.ClrType);
        var table = StoreObjectIdentifier.Table(items.Table, items.Schema);
        string Column(string property) => item.FindProperty(property)?.GetColumnName(table) ?? throw new InvalidOperationException("Usage scalar mapping is missing.");
        var data = files ? new[] { items, Relation(typeof(FileStorageFileContentEntity)) } : blobs ? new[] { items, Relation(typeof(StorageBlobChunk)) } : [items];
        var dimensions = files ? new[] { Relation(typeof(FileStorageDirectoryEntity)) } : blobs ? new[] { Relation(typeof(StorageBlobDimension)), Relation(typeof(StorageBlobDimensionName)) } : [Relation(typeof(StorageDocumentDimension)), Relation(typeof(StorageDocumentDimensionName))];
        if (data.Intersect(dimensions).Any()) throw new InvalidOperationException("Usage allocation groups overlap.");
        return new() { DirectoryScopeColumn = files ? model.FindEntityType(typeof(FileStorageDirectoryEntity)).FindProperty("LocationName").GetColumnName(StoreObjectIdentifier.Table(dimensions[0].Table, dimensions[0].Schema)) : null, Items = items, DataTables = Array.AsReadOnly(data.Distinct().ToArray()), DimensionTables = Array.AsReadOnly(dimensions.Distinct().ToArray()), ScopeColumn = Column(files ? "LocationName" : blobs ? "Container" : "Type"), OriginalColumn = Column(files ? "Length" : blobs ? "OriginalLength" : "ContentLength"), StoredColumn = Column(files || blobs ? "Length" : "StoredContentLength") };
    }
}

/// <summary>Identifies one trusted mapped database relation.</summary>
/// <param name="Schema">The mapped schema, or provider default.</param>
/// <param name="Table">The mapped table name.</param>
/// <example><code>var relation = new StorageUsageRelation("archive", "Documents");</code></example>
public sealed record StorageUsageRelation(string Schema, string Table);
