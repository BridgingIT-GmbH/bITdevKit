// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Configures File Storage usage independently of file operations and monitoring.</summary>
/// <example><code>var options = new FileStorageOptions();</code></example>
public sealed class FileStorageOptions
{
    /// <summary>Gets the independently configurable usage collection settings.</summary>
    /// <example><code>options.UsageCollection.Interval = TimeSpan.FromMinutes(5);</code></example>
    public StorageUsageCollectionOptions UsageCollection { get; set; } = new();
}
