---
goal: Fix the ActiveEntity persistence and source-generator regressions
version: 1
date_created: 2026-12-04
last_updated: 2026-12-06
owner: bITdevKit
status: Completed
tags: [activeentity, bug, persistence, source-generation]
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-brightgreen)

Fix the persistence and generator defects in the ActiveEntity readiness spec before changing the feature's query API or running performance qualification.

## 1. Requirements & Constraints

- **REQ-001.** Reproduce the eight persistence failures with Docker-free SQLite tests and verify stored state through a separate context. Cover transaction ownership, callback cleanup, optimistic concurrency, marker-based deletion, and lookup error propagation.
- **REQ-002.** Verify that a configured shared-context outbox and the entity mutation commit together. Preserve pending events when a write fails.
- **REQ-003.** Compile generated consumer code for all four identifier backings. Cover same-named entities, optional arguments, and generated query execution through the public read lifecycle.
- **CON-001.** Use the repository SDK, pinned packages, and test fixtures. Keep query API additions and performance benchmarking outside this change.

## 2. Implementation Steps

### Implementation Phase 1

- **GOAL-001.** Reproduce persistence and compiler defects before changing runtime or generator behavior.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-001 | Add SQLite ActiveEntity regressions under `tests/Infrastructure.UnitTests/EntityFramework/ActiveEntity/`. Verify typed errors, callback vetoes, reuse of the same context after failure, and persisted rows and metadata. | Yes | 2026-12-04 |
| TASK-002 | Add compiler and execution regressions under `tests/Domain.UnitTests/ActiveEntity/`. Exercise the repository analyzer in actual consumer compilations with generated typed IDs and forwarders. | Yes | 2026-12-04 |

### Implementation Phase 2

- **GOAL-002.** Correct persistence outcomes and generated code.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-003 | In `EntityFrameworkActiveEntityProvider`, distinguish insert, update, and upsert before staging changes. Preserve unrelated tracking state when a write fails and reject an unmergeable duplicate tracked instance. | Yes | 2026-12-04 |
| TASK-004 | Fix keyed existence error propagation, delete vetoes, soft-delete markers and audit persistence, and owned transaction completion. Verify shared-context outbox behavior with the regression suite. | Yes | 2026-12-04 |
| TASK-005 | Fix string-backed typed IDs, namespace-safe generated output names, and forwarder defaults in `src/Domain.CodeGen/`. Correct existing generated query execution defects without redesigning the public query API. | Yes | 2026-12-04 |
| TASK-006 | Run the focused SQLite, domain, and LiteDB ActiveEntity suites. Run additional provider cases where their database fixtures are available. Record exact outcomes and any fixture failures. | Yes | 2026-12-04 |

## 3. Alternatives

- **ALT-001.** A database-neutral unit test cannot verify the transaction and change-tracker side effects reproduced in SQLite. Use relational tests for those paths.

## 4. Dependencies

- **DEP-001.** Repository .NET SDK, EF Core SQLite, LiteDB, xUnit, and Roslyn packages.
- **DEP-002.** SQL Server and PostgreSQL integration fixtures require their configured database services.

## 5. Files

- **FILE-001.** `src/Infrastructure.EntityFramework/ActiveEntity/` and the ActiveEntity runtime in `src/Domain/ActiveEntity/`.
- **FILE-002.** `src/Domain.CodeGen/Model/TypedEntityIdClassGenerator.cs` and `src/Domain.CodeGen/ActiveEntityFeatureGenerator.cs`.
- **FILE-003.** ActiveEntity test projects under `tests/`.

## 6. Testing

- **TEST-001.** Run the ActiveEntity filter in `tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj` and `tests/Domain.UnitTests/Domain.UnitTests.csproj`.
- **TEST-002.** Run the ActiveEntity filter in `tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj` for Docker-free fixtures. Run service-backed fixtures separately.

### Verification results for the correctness fix

| Project | Filter | Result |
|---|---|---|
| Domain.UnitTests | `FullyQualifiedName~ActiveEntity` | 20 passed |
| Infrastructure.UnitTests | `FullyQualifiedName~ActiveEntity` | 34 passed |
| Infrastructure.IntegrationTests | `FullyQualifiedName~LiteDbActiveEntity\|FullyQualifiedName~ActiveEntityInMemoryTests\|FullyQualifiedName~ActiveEntityTypedIdSqliteTests` | 93 passed |

The initial regressions reproduced 12 failing SQLite cases and three failing compiler cases. The focused run covered assigned IDs with four generated backings on SQLite and generated and handwritten IDs on LiteDB.

### Provider verification on 2026-12-05

The follow-up run at `d8ec040f3` passed 334 ActiveEntity integration cases and 24 ActiveEntity domain unit tests. SQL Server and PostgreSQL ran through Testcontainers alongside SQLite, LiteDB, and the DevKit in-memory provider. The shared suite covers tracked and detached saves, nested collections, audit state, typed IDs, and transaction rollback. Its 160 cases comprise 32 cases per provider. The 48 direct EF Core merge cases cover SQL Server, PostgreSQL, and SQLite. [Shared suite](../../tests/Infrastructure.IntegrationTests/ActiveEntity/ActiveEntityProviderContractTests.cs) · [EF Core merge tests](../../tests/Infrastructure.IntegrationTests/EntityFramework/ActiveEntity/GenericEntityMergeStrategyTests.cs) · [In-memory transaction tests](../../tests/Domain.UnitTests/ActiveEntity/ActiveEntityInMemoryTransactionTests.cs)

Run these commands from the repository root with Docker available for the integration suite.

```bash
dotnet test tests/Domain.UnitTests/Domain.UnitTests.csproj --filter 'FullyQualifiedName~ActiveEntity'
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter 'FullyQualifiedName~ActiveEntity'
```

## 7. Risks & Assumptions

- **RISK-001.** EF can keep pending entity and relationship changes after a rejected write. Regression checks use a subsequent operation and independent read to expose leaks.
- **RISK-002.** A failed commit can leave an uncertain database outcome. Observe transaction boundaries independently.

## 8. Related Specifications / Further Reading

[ActiveEntity production readiness](../specs/spec-activeentity-production-readiness.md)
