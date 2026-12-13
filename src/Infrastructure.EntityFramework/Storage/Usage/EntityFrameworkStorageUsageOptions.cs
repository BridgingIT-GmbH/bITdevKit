// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

/// <summary>Configures physical identity without changing item-operation behavior.</summary>
/// <example><code>options.PhysicalStoreId = "archive-database";</code></example>
public sealed class EntityFrameworkStorageUsageOptions
{
    /// <summary>Gets or sets an explicit common database identity for connection aliases.</summary>
    /// <example><code>options.PhysicalStoreId = "archive-database";</code></example>
    public string PhysicalStoreId { get; set; }
}
