// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Collects File Storage usage after host startup without depending on Jobs or File Monitoring.</summary>
/// <example><code>services.AddFileStorage().WithUsageCollection(usage => usage.Enabled(true));</code></example>
public sealed class FileStorageUsageCollectionService(FileStorageOptions options, StorageUsageCollectionCoordinator coordinator,
    IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILogger<FileStorageUsageCollectionService> logger, TimeProvider clock)
    : StorageUsageCollectionBackgroundService(StorageUsageFeature.Files, options.UsageCollection, true, coordinator, scopes, lifetime, logger, clock);
