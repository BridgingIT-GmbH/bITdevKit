// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.DoFiesta.Infrastructure;

using BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Broadcasting;

using BridgingIT.DevKit.Infrastructure.EntityFramework.Auditing;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Caching;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Orchestrations;
using DevKit.Infrastructure.EntityFramework;
using DevKit.Infrastructure.EntityFramework.Messaging;
using DevKit.Infrastructure.EntityFramework.Queueing;
using DevKit.Infrastructure.Notifications;
using Domain.Model;
using Microsoft.EntityFrameworkCore;

/// <summary>Exposes the core module's entities and shared DevKit stores.</summary>
/// <example><code>var context = services.GetRequiredService&lt;CoreDbContext&gt;();</code></example>
public class CoreDbContext(DbContextOptions<CoreDbContext> options) :
    ModuleDbContextBase(options),
    IOutboxDomainEventContext,
    IMessagingContext,
    INotificationOutboxContext,
    IQueueingContext,
    IOrchestrationContext,
    IEntityPermissionContext,
    IFileStorageContext,
    IFileMonitoringContext,
    ILoggingContext,
    IChangeHistoryContext,
    IAuditingDbContext,
    IApplicationCachingContext,
    IMetricsDbContext,
    IBroadcastingContext
{
    /// <summary>Gets active process registrations for application-wide controls.</summary>
    /// <example><code>var nodes = context.BroadcastNodeRegistrations;</code></example>
    public DbSet<BroadcastNodeRegistrationEntity> BroadcastNodeRegistrations { get; set; }

    /// <summary>Gets the configured scopes associated with Broadcast registrations.</summary>
    /// <example><code>var scopes = context.BroadcastNodeScopes;</code></example>
    public DbSet<BroadcastNodeScopeEntity> BroadcastNodeScopes { get; set; }

    /// <summary>Gets the durable metrics measurements and checkpoints.</summary>
    /// <example><code>var records = context.MetricsRecords;</code></example>
    public DbSet<MetricsRecordEntity> MetricsRecords => this.Set<MetricsRecordEntity>();

    /// <summary>Gets the durable clear generation and process fence.</summary>
    /// <example><code>var state = context.MetricsState;</code></example>
    public DbSet<MetricsStateEntity> MetricsState => this.Set<MetricsStateEntity>();

    public DbSet<TodoItem> TodoItems { get; set; }

    public DbSet<Subscription> Subscriptions { get; set; }

    public DbSet<BrokerMessage> BrokerMessages { get; set; }

    /// <summary>Stores metadata and content for all queued notification types.</summary>
    /// <example><code>var rows = context.NotificationOutbox;</code></example>
    public DbSet<NotificationOutboxEntity> NotificationOutbox { get; set; }

    public DbSet<QueueMessage> QueueMessages { get; set; }

    public DbSet<OrchestrationInstance> OrchestrationInstances { get; set; }

    public DbSet<OrchestrationHistory> OrchestrationHistory { get; set; }

    public DbSet<OrchestrationSignal> OrchestrationSignals { get; set; }

    public DbSet<OrchestrationTimer> OrchestrationTimers { get; set; }

    public DbSet<OutboxDomainEvent> OutboxDomainEvents { get; set; }

    public DbSet<EntityPermission> EntityPermissions { get; set; }

    public DbSet<FileStorageFileEntity> StorageFiles { get; set; }

    public DbSet<FileStorageFileContentEntity> StorageFileContents { get; set; }

    public DbSet<FileStorageDirectoryEntity> StorageDirectories { get; set; }

    public DbSet<FileEventEntity> FileEvents { get; set; }

    public DbSet<LogEntry> LogEntries { get; set; }

    public DbSet<ChangeHistoryEntry> ChangeHistory { get; set; }

    /// <inheritdoc />
    public DbSet<AuditRecordEntity> AuditRecords { get; set; }

    /// <inheritdoc />
    public DbSet<AuditActionEntity> AuditActions { get; set; }

    /// <inheritdoc />
    public DbSet<AuditEntityChangeEntity> AuditEntityChanges { get; set; }

    /// <inheritdoc />
    public DbSet<AuditStoreStateEntity> AuditStoreState { get; set; }

    /// <inheritdoc />
    public DbSet<CacheStoreEntity> CacheStores { get; set; }

    /// <inheritdoc />
    public DbSet<CacheCollectionEntity> CacheCollections { get; set; }

    /// <inheritdoc />
    public DbSet<CacheContractEntity> CacheContracts { get; set; }

    /// <inheritdoc />
    public DbSet<CacheKeyEntity> CacheKeys { get; set; }

    /// <inheritdoc />
    public DbSet<CacheEntryEntity> CacheEntries { get; set; }

    /// <inheritdoc />
    public DbSet<CachePayloadEntity> CachePayloads { get; set; }

    /// <inheritdoc />
    public DbSet<CacheChunkEntity> CacheChunks { get; set; }

    /// <inheritdoc />
    public DbSet<CacheDimensionEntity> CacheDimensions { get; set; }

    /// <inheritdoc />
    public DbSet<CacheFenceEntity> CacheFences { get; set; }

    /// <inheritdoc />
    public DbSet<CacheOwnershipEntity> CacheOwnerships { get; set; }

    /// <inheritdoc />
    public DbSet<CacheReaderEntity> CacheReaders { get; set; }

    /// <inheritdoc />
    public DbSet<CacheOperationEntity> CacheOperations { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasSequence<int>("TodoItemSequence")
            .StartsAt(1).IncrementsBy(1);

        base.OnModelCreating(modelBuilder);
        if (!this.Database.IsRelational()) return;

        // Host-owned initialization is part of the sample's EnsureCreated schema.
        modelBuilder.Entity<AuditStoreStateEntity>().Property(state => state.StoreId).HasDefaultValueSql("NEWID()");
        modelBuilder.Entity<AuditStoreStateEntity>().Property(state => state.StoreEpoch).HasDefaultValueSql("NEWID()");
        modelBuilder.Entity<AuditStoreStateEntity>().HasData(new
        {
            Singleton = 1, PublishedPosition = 0L, LifecycleGeneration = 0L, RemovedThroughPosition = 0L,
            RejectCompletedBeforeUtcTicks = 0L, ArchiveCompletedBeforeUtcTicks = 0L
        });
    }
}
