---
goal: Compact EF storage lookup indexes and remove the blob lease index
version: 1.0
date_created: 2026-12-02
last_updated: 2026-12-02
owner: bITdevKit maintainers
status: 'In progress'
tags: [refactor, storage, blobs, documents, entity-framework, indexes]
---

# Introduction

![Status: In progress](https://img.shields.io/badge/status-In%20progress-yellow)

Store Blob Storage and Document Storage lookup hashes as full binary SHA-256 digests in fresh relational schemas. Remove the standalone blob lease timestamp index. Document how the resulting indexes support storage operations. Repeat the performance measurements later on one machine with matched baseline and optimized runs.

## 1. Requirements & Constraints

- **REQ-001**. Map `StorageBlob.ContainerHash`, `StorageBlob.NameHash`, `StorageDocument.TypeHash`, `StorageDocument.PartitionKeyHash`, and `StorageDocument.RowKeyHash` to 32-byte binary values. Keep the CLR properties as lowercase 64-character hexadecimal strings. The expected store types are SQL Server `binary(32)`, PostgreSQL `bytea`, and SQLite `BLOB`.
- **REQ-002**. Keep the unique index on `(ContainerHash, NameHash)` for blobs and `(TypeHash, PartitionKeyHash, RowKeyHash)` for documents. Remove only `[Index(nameof(LeaseAcquiredUntil))]`. Retain the lease fields and the row ID, version, and timestamp checks. Keep the blob `ExpiresAt` index and the document `(TypeHash, ExpiresAtUnixMilliseconds)` index used by retention. The document model already has no standalone lease index.
- **REQ-003**. Preserve logical key normalization, uniqueness, raw-key comparisons, compiled batch lookups, paging order and token formats, mutation behavior, and retention. Keep the logical and stored content checksums separate from the lookup digest mapping.
- **REQ-004**. Document the database optimizations next to the relevant mappings and declarations. Add `## Appendix B: EF Core database schema and indexes` to each storage guide and link it from the EF provider setup section.
- **CON-001**. Target fresh databases. Create the updated schema directly from the EF model. Data conversion, backfill, and new migration files are outside scope.
- **CON-002**. Defer performance runs and result updates until the team has a benchmark machine. Keep existing measurements identified by their original schema and environment. Functional checks and schema verification are part of implementation.
- **CON-003**. Preserve the existing text representation for EF Cosmos document contexts that call `ExcludeDocumentDimensions()`. Scope the binary change to the three relational providers.
- **PAT-001**. Discover the configuration through the existing `[EntityTypeConfiguration]` annotations on the two owner entities. Declare index shapes with `[Index]` and register the custom converter inside the attached configuration classes. The relational change requires no new host `OnModelCreating` call or provider-specific store type string.

## 2. Implementation Steps

### Implementation Phase 1

- GOAL-001. Both annotated owner entities produce the expected fresh relational schema. The Cosmos document model retains its original hash mapping.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-001 | In `src/Infrastructure.EntityFramework/Storage/StorageLookupHashConfiguration.cs`, add public static `StorageLookupHashConfiguration` with public static `PropertyBuilder<string> Configure(PropertyBuilder<string> property)`. Use a shared private static readonly `ValueConverter<string, byte[]>` with `hex => Convert.FromHexString(hex)` and `bytes => Convert.ToHexStringLower(bytes)`. Apply `HasConversion(Converter).HasMaxLength(32).IsFixedLength()`. Let each relational provider choose the column type. Add XML documentation and examples that explain the CLR and database representations. | ✅ | 2026-12-02 |
| TASK-002 | Depends on TASK-001. In `src/Infrastructure.EntityFramework/Storage/Blobs/Entities/BlobRowIdConfiguration.cs`, extend `BlobRowIdConfiguration.Owner.Configure` to call the shared mapping for `ContainerHash` and `NameHash`. In `StorageBlob.cs` in the same directory, remove the two lookup-hash `MaxLength` attributes and the index declaration for `LeaseAcquiredUntil`. Keep `MaximumLookupHashLength` as the public CLR hex length. Update the XML examples and document the unique key, prefix index, `ExpiresAt` index, and primary-key-scoped lease check. In `StorageBlobChunk.cs` document how its composite primary key supports ordered chunk reads and the inline join. | ✅ | 2026-12-02 |
| TASK-003 | Depends on TASK-001. In `src/Infrastructure.EntityFramework/Storage/Documents/Entities/DocumentRowIdConfiguration.cs`, extend `DocumentRowIdConfiguration.Owner.Configure` to call the shared mapping for `TypeHash`, `PartitionKeyHash`, and `RowKeyHash`. In `StorageDocument.cs` in the same directory, remove the three lookup-hash `MaxLength(64)` attributes. Document which document queries use each existing index and the role of the hash tie-breakers. In `src/Infrastructure.EntityFramework/Storage/Documents/DocumentStoreModelBuilderExtensions.cs`, extend the existing `ExcludeDocumentDimensions` compatibility path to clear the converter and fixed-length facet for all three hashes and restore maximum length 64. | ✅ | 2026-12-02 |
| TASK-004 | Depends on TASK-002 and TASK-003. In both `Storage/{Blobs,Documents}/Entities` directories under `src/Infrastructure.EntityFramework`, document the Dimension owner/name keys, the binary dictionary hash index, and the typed value indexes in `StorageBlobDimension.cs`, `StorageBlobDimensionName.cs`, `StorageDocumentDimension.cs`, and `StorageDocumentDimensionName.cs`. Explain the UUIDv7 local-write ordering and optional bytewise collation in the existing owner and child configuration comments. Keep the existing schema of those keys and indexes. | ✅ | 2026-12-02 |

### Implementation Phase 2

- GOAL-002. The actual annotated model passes schema checks on all three providers. Existing storage contracts pass on fresh databases on the supported engines.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-005 | Depends on TASK-002 and TASK-003. Update `Model_WithBlobStorageConfiguration_ContainsRequiredStorageBlobColumns` and `StorageBlob_WithConfiguration_HasUniqueContainerHashAndNameHashLookup` in `tests/Infrastructure.UnitTests/EntityFramework/Storage/Blobs/EntityFrameworkBlobStorageModelTests.cs`. Assert that the timestamp column is present and the standalone lease index is absent. Extend the existing three-provider model theory in `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Dimensions/StorageDimensionsSchemaProofTests.cs` to inspect the five lookup columns and the two unique indexes. Extend `CosmosModel_WithExplicitExclusions_PreservesExistingStorageShape` to assert that all three Cosmos lookup fields remain string-mapped. | ✅ | 2026-12-02 |
| TASK-006 | Depends on TASK-002 and TASK-003. In `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Dimensions/`, update direct owner rows and lookup predicates in `StorageDimensionsSchemaProofTests.cs`, `StorageDimensionsDatabaseProofTests.cs`, `StorageDimensionsSearchProofTests.cs`, and `StorageDimensionsOwnerQueryProofTests.cs` to use `HashHelper.ComputeSha256` over the corresponding logical fields. Check other direct seeds and direct SQL uses in `tests/Infrastructure.UnitTests/EntityFramework/Storage/` and `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/` for the five lookup columns. Bind raw SQL inputs to the binary provider representation when the tests bypass EF. Leave payload checksums and Dimension name digests as defined by their own models. | ✅ | 2026-12-02 |
| TASK-007 | Depends on TASK-005 and TASK-006. Run TEST-001 through TEST-005 in order, using fresh test databases. Reuse the existing SQL Server and PostgreSQL fixtures when available. Run container-independent model and SQLite checks regardless of container availability. Report actual execution and fixture skips by provider. | | |

Verification on 2026-12-02 passed 126 focused infrastructure unit tests and 17 integration cases. Integration coverage included generated schemas and binary query parameters for SQL Server, PostgreSQL, and SQLite, the Cosmos model, and live SQLite paging, batch reads, and retention. Live SQL Server and PostgreSQL checks remain open because the local Docker socket denied access. The earlier full infrastructure unit run stopped after identifying a query-count fixture failure. The focused rerun includes the corrected fixture.

### Implementation Phase 3

- GOAL-003. The feature guides and related references describe the schema and distinguish mechanical size changes from measured performance.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-008 | Depends on TASK-002 and TASK-004. Add the Appendix B heading to `docs/features-storage-blobs.md`. Describe annotation discovery, the provider type mapping, the unique hash key and prefix index, UUIDv7 owner IDs and optional collation, chunk primary key, single-query inline reads and compiled batch reads, Dimension indexes, and expiration sweeps. Explain that lease acquisition targets a row by ID and version and checks `LeaseAcquiredUntil` on that row. Explain what work index removal avoids. Record the SQL Server hash-key calculation of 256 to 64 bytes excluding index overhead. | ✅ | 2026-12-02 |
| TASK-009 | Depends on TASK-003 and TASK-004. Add the Appendix B heading to `docs/features-storage-documents.md`. Describe annotation discovery, the provider type mapping, UUIDv7 and optional collation, compiled reads, the unique three-hash key, raw-key prefix and type-wide keyset paging indexes, the retention index and existing optional filter, and the owner visibility and typed Dimension indexes. Record the SQL Server hash-key calculation of 384 to 96 bytes excluding index overhead. Explain that the four other owner indexes also contain `TypeHash`. | ✅ | 2026-12-02 |
| TASK-010 | Depends on TASK-008 and TASK-009. In both existing Appendix A sections, identify the recorded figures as measurements from before the binary hash changes. Keep the reported figures and add links to Appendix B. Update `docs/specs/spec-application-storage-blobs.md` under `EF Core Indexes` to describe the actual composite chunk primary key, unique hash index, prefix index, and `ExpiresAt` index. Add a dated follow-up to `docs/adr/0033-time-ordered-ef-blob-row-ids.md` to record the lease index removal, continued use of the expiration index, and the lookup key compaction. Preserve historical measurements. | ✅ | 2026-12-02 |

### Implementation Phase 4

- GOAL-004. Deferred. Record comparable before-and-after performance and update both performance appendices after access to a benchmark machine. This phase is independent of functional acceptance.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-011 | Depends on TASK-007 and TASK-010. Before rerunning, update post-change raw SQL and bulk seeds in `benchmarks/Application.Benchmarks/` for the binary lookup representation. Start with `BlobStorageEfSqlServerReadBenchmarkEnvironment.cs`, `BlobStorageEfSqlServerLargeTableReadBenchmarks.cs`, `DocumentStorageEfSqlServerBenchmarkEnvironment.cs`, and `DocumentStorageEfSqlServerLargeTableBenchmarks.cs`. Audit direct references to the five lookup columns in the storage write and Dimensions qualification harnesses in that project. Use binary parameters and row values for raw operations, and map raw binary results back to lowercase hex where the harness uses hex lookup dictionaries. Keep EF inputs as hex strings. Verify that both baseline and optimized fixtures create and query their own fresh schemas successfully. | | |
| TASK-012 | Depends on TASK-011. On one machine, run pre-change baseline `7e15039ec40d4ef3ebb84635f3143cfd060041e6` and the optimized revision with the same SQL Server version, resource limits, dataset, payload sizes, concurrency, and cache conditions. Use the existing large-table key lookup, batch read, paging, and sustained-write workloads. Compare index pages, logical reads, CPU time, and read and write latency. Record environment details and the two revisions. Publish measured values in the relevant Appendix A sections of `docs/features-storage-blobs.md` and `docs/features-storage-documents.md`. | | |

## 3. Alternatives

- **ALT-001**. A SQL Server `[Column(TypeName = "binary(32)")]` attribute specifies a store type. It would couple the shared entity to SQL Server and would still require hex conversion.
- **ALT-002**. Changing the CLR hashes to `byte[]` would move byte comparisons into the provider and require changes to batch dictionaries, query predicates, and paging. The converter keeps those paths on their current CLR types.
- **ALT-003**. A filtered lease index can serve a query that discovers rows by active lease. Current blob operations target known rows by key and use the expiration index to discover retention candidates.

## 4. Dependencies

- **DEP-001**. Use the SDK selected by `global.json` and the EF Core, SQL Server, PostgreSQL, and SQLite package versions in `Directory.Packages.props`.
- **DEP-002**. The SQL Server and PostgreSQL live checks use the repository's existing integration fixtures. Generated SQL and model inspection require no server connection.
- **DEP-003**. The deferred performance comparison needs a benchmark machine and both source revisions. Keep seed and raw query adjustments with that work.

## 5. Files

- **FILE-001**. `src/Infrastructure.EntityFramework/Storage/StorageLookupHashConfiguration.cs` contains the shared relational mapping.
- **FILE-002**. `src/Infrastructure.EntityFramework/Storage/Blobs/Entities/` contains the blob owner and chunk mappings, lease index removal, and Dimension documentation. TASK-002 and TASK-004 list the affected files.
- **FILE-003**. `src/Infrastructure.EntityFramework/Storage/Documents/Entities/` and `src/Infrastructure.EntityFramework/Storage/Documents/DocumentStoreModelBuilderExtensions.cs` contain the document owner mapping, Dimension documentation, and Cosmos compatibility path.
- **FILE-004**. `tests/Infrastructure.UnitTests/EntityFramework/Storage/Blobs/EntityFrameworkBlobStorageModelTests.cs` and the integration-test files under `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Dimensions/` cover the model and use digest-shaped fixtures. TASK-005 and TASK-006 identify the checks and directly affected fixtures. `StorageFilterQueryProofTests.cs` also verifies the compiled document batch path with distinct keys and a missing key. `EntityFrameworkBlobStoreProviderRelationalReadTests.cs` counts batches serially on its shared SQLite connection.
- **FILE-005**. `docs/features-storage-blobs.md`, `docs/features-storage-documents.md`, `docs/specs/spec-application-storage-blobs.md`, and `docs/adr/0033-time-ordered-ef-blob-row-ids.md` describe the changes.
- **FILE-006**. `benchmarks/Application.Benchmarks/` contains the deferred harness and measurements. TASK-011 identifies the raw SQL and bulk seed paths that need review.

## 6. Testing

- **TEST-001**. Run `dotnet test tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj --filter 'FullyQualifiedName~EntityFrameworkBlobStorageModelTests|FullyQualifiedName~EntityFrameworkBlobStoreProvider|FullyQualifiedName~DocumentDimensionsModelTests'`. Verify owner model expectations and blob lease and lookup behavior.
- **TEST-002**. Run `dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter 'FullyQualifiedName~StorageDimensionsSchemaProofTests'`. Assert the five columns have CLR type `string`, converter provider type `byte[]`, and the expected store types for each provider. Round-trip `HashHelper.ComputeSha256("lookup-54")`, which yields `00a3106d0c3d46b4b6993a2d663795241f5750713535f909eb0f25761e035dd7` and assert byte length 32 and exact hex equality. Assert unique column order on both owner indexes, that the blob lease index is absent, that both retention indexes exist, and that the Cosmos exclusions preserve string hashes. Verify the fresh DDL generates the same index definitions.
- **TEST-003**. Run `dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter 'FullyQualifiedName~BlobStoreProviderContractTests|FullyQualifiedName~DocumentStoreProviderTests|FullyQualifiedName~DocumentStoreConcurrencyContractTests|FullyQualifiedName~StorageDimensionsDatabaseProofTests|FullyQualifiedName~StorageDimensionsSearchProofTests|FullyQualifiedName~StorageDimensionsOwnerQueryProofTests'`. Verify exact and batched reads, case-distinct keys across pages, uniqueness, writes, expiration, and filtered Dimension queries on fresh schemas. Check the compiled batch path with multiple hashes and a missing key.
- **TEST-004**. Run `dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter 'FullyQualifiedName~EntityFrameworkBlobReliabilityTests|FullyQualifiedName~EntityFrameworkDocumentReliabilityTests'`. Verify lease contention, committed writes, and retention sweeps. Use the existing close-to-production fixtures and report actual SQL engine coverage.
- **TEST-005**. Inspect the generated lookup query SQL with `ToQueryString()` for single-key equality, multiple keys, and the paging tie-breaker in the model tests from TASK-005. Confirm that lookup parameters use binary values and that the SQL compares the columns directly. Verify `git diff --check` after the code and documentation changes.
- **TEST-006**. Deferred with Phase 4. Record the benchmark procedures, before-and-after revisions, index page counts, and read and write results. Keep data separate from the deterministically calculated hash-key widths.

## 7. Risks & Assumptions

- **RISK-001**. A LINQ provider can translate a single hash equality and handle a collection of hashes differently. A standalone EF probe generated the expected schema and representative lookup SQL for all three providers and executed a SQLite compiled batch. Use the real store contract tests to verify the compiled paths and pagination.
- **RISK-002**. Fixtures and benchmarks that bypass the converter may still supply short placeholder strings or text SQL parameters. Use real SHA-256 hex strings for EF fixtures and binary values for raw relational SQL. Benchmark execution against the new schema depends on TASK-011.
- **RISK-003**. The binary key-width reduction excludes row locators, page overhead, fill factor, and compression. The observed performance impact depends on workload and requires the deferred comparison.
- **ASSUMPTION-001**. The schema can be created afresh because there are no customer databases to upgrade.
- **ASSUMPTION-002**. Annotation-based registration includes the existing entity-level attribute that discovers `IEntityTypeConfiguration<T>`. The conversion itself runs in that configuration class.

## 8. Related Specifications / Further Reading

- [Blob Storage feature guide](../docs/features-storage-blobs.md)
- [Document Storage feature guide](../docs/features-storage-documents.md)
- [Blob Storage specification](../docs/specs/spec-application-storage-blobs.md)
- [Document Storage paging specification](../docs/specs/spec-application-storage-documents-paging.md)
- [Time-ordered EF blob row IDs](../docs/adr/0033-time-ordered-ef-blob-row-ids.md)
- [EF Core value conversions](https://learn.microsoft.com/en-us/ef/core/modeling/value-conversions)
