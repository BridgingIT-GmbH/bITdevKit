// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Collects blobs usage independently of retention maintenance.</summary>
/// <example><code>services.AddBackgroundWorker&lt;BlobStorageUsageCollectionService, BlobStorageUsageCollectionService&gt;();</code></example>
public sealed class BlobStorageUsageCollectionService(BlobStorageOptions options, StorageUsageCollectionCoordinator coordinator,
    IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILogger<BlobStorageUsageCollectionService> logger, TimeProvider clock)
    : StorageUsageCollectionBackgroundService(StorageUsageFeature.Blobs, options.UsageCollection, options.IsEnabled, coordinator, scopes, lifetime, logger, clock);
