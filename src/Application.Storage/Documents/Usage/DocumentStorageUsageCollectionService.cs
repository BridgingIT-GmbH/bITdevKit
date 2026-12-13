// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Collects documents usage independently of retention maintenance.</summary>
/// <example><code>services.AddBackgroundWorker&lt;DocumentStorageUsageCollectionService, DocumentStorageUsageCollectionService&gt;();</code></example>
public sealed class DocumentStorageUsageCollectionService(DocumentStorageOptions options, StorageUsageCollectionCoordinator coordinator,
    IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILogger<DocumentStorageUsageCollectionService> logger, TimeProvider clock)
    : StorageUsageCollectionBackgroundService(StorageUsageFeature.Documents, options.UsageCollection, options.IsEnabled, coordinator, scopes, lifetime, logger, clock);
