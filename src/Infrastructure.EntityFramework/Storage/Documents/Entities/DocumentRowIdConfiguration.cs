// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>Maps the document primary key and the matching Dimension foreign key.</summary>
/// <example><code>modelBuilder.ApplyConfiguration(new DocumentRowIdConfiguration.Owner());</code></example>
public static class DocumentRowIdConfiguration
{
    /// <summary>Maps document row IDs and binary lookup hashes.</summary>
    /// <example><code>modelBuilder.ApplyConfiguration(new DocumentRowIdConfiguration.Owner());</code></example>
    public sealed class Owner : IEntityTypeConfiguration<StorageDocument>
    {
        /// <summary>Stores UUIDv7 IDs as lowercase hexadecimal text and lookup hashes as binary digests.</summary>
        /// <param name="builder">The document entity builder.</param>
        /// <example><code>new DocumentRowIdConfiguration.Owner().Configure(modelBuilder.Entity&lt;StorageDocument&gt;());</code></example>
        public void Configure(EntityTypeBuilder<StorageDocument> builder)
        {
            // The UUIDv7 timestamp leads the stored text. The optional bytewise collation fixes its sort order.
            StorageRowIdConfiguration.Configure(builder.Property(row => row.Id)).ValueGeneratedNever();
            StorageLookupHashConfiguration.Configure(builder.Property(row => row.TypeHash));
            StorageLookupHashConfiguration.Configure(builder.Property(row => row.PartitionKeyHash));
            StorageLookupHashConfiguration.Configure(builder.Property(row => row.RowKeyHash));
        }
    }

    /// <summary>Maps the Dimension foreign key to the same representation as the owner key.</summary>
    /// <example><code>modelBuilder.ApplyConfiguration(new DocumentRowIdConfiguration.Dimension());</code></example>
    public sealed class Dimension : IEntityTypeConfiguration<StorageDocumentDimension>
    {
        /// <summary>Stores the Dimension's document ID as fixed-width lowercase UUID text.</summary>
        /// <param name="builder">The Dimension entity builder.</param>
        /// <example><code>new DocumentRowIdConfiguration.Dimension().Configure(modelBuilder.Entity&lt;StorageDocumentDimension&gt;());</code></example>
        public void Configure(EntityTypeBuilder<StorageDocumentDimension> builder)
            => StorageRowIdConfiguration.Configure(builder.Property(row => row.DocumentId));
    }
}
