-- Fresh node-aware metrics schema. Existing metrics schemas require an explicit operator replacement.
-- No application tables are dropped and no data migration is performed.
IF SCHEMA_ID(N'core') IS NULL EXEC(N'CREATE SCHEMA [core]');
GO

IF OBJECT_ID(N'[core].[__Metrics_Records]', N'U') IS NOT NULL AND COL_LENGTH(N'core.__Metrics_Records', N'OwnershipKind') IS NULL
    THROW 51000, 'Existing metrics schema is unsupported. Install a fresh metrics schema explicitly.', 1;
GO

IF OBJECT_ID(N'[core].[__Metrics_Records]', N'U') IS NULL
BEGIN
    CREATE TABLE [core].[__Metrics_Records] (
        [OwnershipKind] int NOT NULL,
        [OwnerKey] varchar(64) NOT NULL,
        [NodeId] varchar(128) NOT NULL,
        [NodeKey] varchar(64) NOT NULL,
        [RunId] uniqueidentifier NOT NULL,
        [ResourceId] varchar(64) NOT NULL,
        [CollectedByNodeId] varchar(128) NOT NULL,
        [CollectedByRunId] uniqueidentifier NOT NULL,
        [ResourceLeaseToken] uniqueidentifier NOT NULL,
        [ResourceLeaseFence] bigint NOT NULL,
        [CollectionVersion] bigint NOT NULL,
        [CollectionRequestId] uniqueidentifier NULL,
        [Id] varchar(64) NOT NULL,
        [Generation] bigint NOT NULL,
        [Kind] int NOT NULL,
        [SourceKey] varchar(128) NOT NULL,
        [StreamKey] varchar(64) NOT NULL,
        [Feature] varchar(64) NOT NULL,
        [MetricName] nvarchar(256) NOT NULL,
        [PhysicalSourceKey] varchar(64) NOT NULL,
        [ClientKey] varchar(64) NOT NULL,
        [ScopeKind] int NOT NULL,
        [ScopeKey] varchar(64) NOT NULL,
        [ObservedAt] bigint NOT NULL,
        [ExpiresAt] bigint NOT NULL,
        [WriterRunId] uniqueidentifier NOT NULL,
        [CaptureSequence] bigint NOT NULL,
        [PayloadVersion] int NOT NULL,
        [PayloadBytes] int NOT NULL,
        [PayloadJson] nvarchar(max) NOT NULL,
        CONSTRAINT [PK___Metrics_Records] PRIMARY KEY ([Id])
    );
    CREATE INDEX [IX___Metrics_Records_Generation_Kind_StreamKey_ObservedAt_Id_ExpiresAt_PayloadBytes] ON [core].[__Metrics_Records] ([Generation], [Kind], [StreamKey], [ObservedAt] DESC, [Id] DESC, [ExpiresAt], [PayloadBytes]);
    CREATE INDEX [IX___Metrics_Records_Generation_Kind_SourceKey_StreamKey_Id_ObservedAt_ExpiresAt_PayloadBytes] ON [core].[__Metrics_Records] ([Generation], [Kind], [SourceKey], [StreamKey], [Id], [ObservedAt], [ExpiresAt], [PayloadBytes]);
    CREATE INDEX [IX___Metrics_Records_ExpiresAt_Id] ON [core].[__Metrics_Records] ([ExpiresAt], [Id]);
    CREATE INDEX [IX___Metrics_Records_Generation_Id] ON [core].[__Metrics_Records] ([Generation], [Id]);
    CREATE INDEX [IX___Metrics_Records_Generation_Kind_OwnershipKind_SourceKey_StreamKey_Id_ObservedAt_ExpiresAt_PayloadBytes] ON [core].[__Metrics_Records] ([Generation], [Kind], [OwnershipKind], [SourceKey], [StreamKey], [Id], [ObservedAt], [ExpiresAt], [PayloadBytes]);
    CREATE INDEX [IX___Metrics_Records_Generation_Kind_OwnershipKind_NodeKey_SourceKey_StreamKey_Id_ObservedAt_ExpiresAt_PayloadBytes] ON [core].[__Metrics_Records] ([Generation], [Kind], [OwnershipKind], [NodeKey], [SourceKey], [StreamKey], [Id], [ObservedAt], [ExpiresAt], [PayloadBytes]);
    CREATE INDEX [IX___Metrics_Records_Generation_Kind_OwnershipKind_RunId_SourceKey_StreamKey_Id_NodeKey_ObservedAt_ExpiresAt_PayloadBytes] ON [core].[__Metrics_Records] ([Generation], [Kind], [OwnershipKind], [RunId], [SourceKey], [StreamKey], [Id], [NodeKey], [ObservedAt], [ExpiresAt], [PayloadBytes]);
    CREATE INDEX [IX___Metrics_Records_Generation_Kind_OwnershipKind_ResourceId_SourceKey_StreamKey_Id_ObservedAt_ExpiresAt_PayloadBytes] ON [core].[__Metrics_Records] ([Generation], [Kind], [OwnershipKind], [ResourceId], [SourceKey], [StreamKey], [Id], [ObservedAt], [ExpiresAt], [PayloadBytes]);
END;
GO

IF OBJECT_ID(N'[core].[__Metrics_State]', N'U') IS NULL
BEGIN
    CREATE TABLE [core].[__Metrics_State] (
        [Kind] int NOT NULL,
        [SchemaVersion] int NOT NULL,
        [NodeId] varchar(128) NOT NULL,
        [ResourceId] varchar(64) NOT NULL,
        [Feature] varchar(64) NOT NULL,
        [Token] uniqueidentifier NOT NULL,
        [Fence] bigint NOT NULL,
        [LeaseExpiresAt] bigint NOT NULL,
        [LastSeenAt] bigint NOT NULL,
        [ProcessStartedAt] bigint NOT NULL,
        [ReferencedExpiresAt] bigint NOT NULL,
        [KeepUntil] bigint NOT NULL,
        [MetadataJson] nvarchar(max) NOT NULL,
        [PendingRequestId] uniqueidentifier NULL,
        [RequestedAt] bigint NULL,
        [RequestExpiresAt] bigint NULL,
        [CompletedRequestId] uniqueidentifier NULL,
        [CompletedRequestAt] bigint NULL,
        [Id] varchar(64) NOT NULL,
        [Generation] bigint NOT NULL,
        [WriterRunId] uniqueidentifier NOT NULL,
        [LastClearId] uniqueidentifier NULL,
        [ClearedAt] bigint NULL,
        [ConcurrencyVersion] uniqueidentifier NOT NULL,
        [NodeKey] varchar(64) NOT NULL,
        [MetadataExpiresAt] bigint NOT NULL,
        [CatalogKey] varchar(256) NOT NULL,
        [MetadataBytes] int NOT NULL,
        CONSTRAINT [PK___Metrics_State] PRIMARY KEY ([Id])
    );
    CREATE INDEX [IX___Metrics_State_Kind_CatalogKey_Id] ON [core].[__Metrics_State] ([Kind], [CatalogKey], [Id]);
    CREATE INDEX [IX___Metrics_State_Kind_NodeKey_CatalogKey_Id] ON [core].[__Metrics_State] ([Kind], [NodeKey], [CatalogKey], [Id]);
    CREATE INDEX [IX___Metrics_State_Kind_Feature_CatalogKey_Id] ON [core].[__Metrics_State] ([Kind], [Feature], [CatalogKey], [Id]);
    CREATE INDEX [IX___Metrics_State_MetadataExpiresAt_Id] ON [core].[__Metrics_State] ([MetadataExpiresAt], [Id]);
END;
GO
