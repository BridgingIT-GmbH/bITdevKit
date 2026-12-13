---
goal: Complete ActiveEntity production qualification
version: 1
date_created: 2026-12-06
last_updated: 2026-12-07
owner: bITdevKit
status: 'Completed'
tags: [activeentity, testing, benchmarks]
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-green)

Complete the remaining ActiveEntity work in four phases. The existing correctness baseline covers all five providers. The acceptance cases and benchmark protocol in the production-readiness specification define release qualification.

## 1. Requirements & Constraints

- **REQ-001.** Run the same shared cases per provider, starting from the 32-case Phase 1 baseline. Run SQLite, LiteDB, and DevKit in-memory with Docker unavailable. Run SQL Server and PostgreSQL on the Docker-enabled lane.
- **REQ-002.** Qualify generated and explicit query APIs for equivalent results, database calls, cancellation, typed errors, and compiler diagnostics.
- **REQ-003.** Qualify concurrent writes, owned transaction completion, and backend-specific recovery.
- **REQ-004.** Record equivalent benchmark runs, publish the runnable maintenance-ticket walkthrough, and document backend qualification.
- **CON-001.** Use disposable test data, the pinned SDK and packages, and sequential builds and tests in this checkout. The readiness decision accepts the tested LiteDB prerelease and the recorded benchmarks.
- **CON-002.** Run the recovery probe from the existing Infrastructure integration-test executable and run benchmarks from the existing Application benchmarks project.
- **SEC-001.** Keep credentials and entity values out of published diagnostics and benchmark artifacts.
- **PAT-001.** Reuse the shared test bodies, existing provider fixtures, and BenchmarkDotNet runner.

## 2. Implementation Steps

### Implementation Phase 1

**Completed on 2026-12-06.**

- **GOAL-001.** Pass 96 local shared cases with Docker unavailable and 160 shared cases with Docker available.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-001 | In `tests/Infrastructure.IntegrationTests/ActiveEntity/ActiveEntityProviderContractTests.cs`, move the existing tests into an abstract base that takes the provider name and optional `TestEnvironmentFixture`. Convert provider-only theories to facts and keep both detached flags as inline theory rows. Add five concrete provider classes. Apply the Docker collection only to the SQL Server and PostgreSQL classes. Use the existing LiteDB collection for LiteDB. | Yes | 2026-12-06 |
| TASK-002 | In `tests/Infrastructure.IntegrationTests/EntityFramework/ActiveEntity/GenericEntityMergeStrategyTests.cs`, attach the Docker collection to the SQL Server and PostgreSQL subclasses. Run the SQLite subclass with its existing in-memory connection and no server fixture. | Yes | 2026-12-06 |
| TASK-003 | After TASK-001 and TASK-002, run TEST-001 and TEST-002. Record the results and filter commands under the qualification checklist in `docs/specs/spec-activeentity-production-readiness.md`. | Yes | 2026-12-06 |

### Implementation Phase 2

**Completed on 2026-12-06.**

- **GOAL-002.** Satisfy the query and compiler checks in AC-09, AC-15, AC-16, and AC-21 through AC-23. Depends on Phase 1. Move performance measurements to Phase 4.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-004 | Extend `tests/Domain.UnitTests/ActiveEntity/ActiveEntityGeneratorRegressionTests.cs` using the Roslyn generator driver. Compile the missing AC-15 consumer cases and assert diagnostic IDs and source locations. Fix failures in `src/Domain.CodeGen/ActiveEntityFeatureGenerator.cs` and `src/Domain.CodeGen/Model/TypedEntityIdClassGenerator.cs`. | Yes | 2026-12-06 |
| TASK-005 | Extend `ActiveEntityProviderContractTests.cs` with typed named filters and a tied two-key sort. Execute independent count, list, and projection branches against one seed and compare generated and explicit calls. Check the original query after each branch and compare behavior invocation, typed errors, cancellation, and page totals. Fix failures in `src/Domain/ActiveEntity/ActiveEntityQueryBase.cs` and in the affected provider. Add SQL or native call checks for supported projections and typed child reads. Verify the generated-query and typed ID read cases in AC-11. Run TEST-003 after TASK-004. | Yes | 2026-12-06 |

### Implementation Phase 3

**Completed on 2026-12-06.**

- **GOAL-003.** Verify the remaining write and recovery acceptance cases. Depends on Phase 2.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-006 | In `ActiveEntityProviderContractTests.cs`, add two-scope assigned-key insert and upsert races with time-bounded barriers. Assert typed outcomes, the committed value, record count, and concurrency version. Complete the shared write and lifecycle cases in AC-01 through AC-08 and AC-17, including the remaining generated-ID write cases from AC-11. | Yes | 2026-12-06 |
| TASK-007 | For AC-04 through AC-06, AC-12, and AC-13, extend `tests/Infrastructure.UnitTests/EntityFramework/ActiveEntity/ActiveEntityPersistenceRegressionTests.cs` and the EF Core integration suite. Inject commit faults and verify retry-enabled SQL Server rejects the delegate before execution. Assert parameterized lookups, tracking behavior, and persisted state. Add diagnostic assertions for AC-20 without recording protected values. | Yes | 2026-12-06 |
| TASK-008 | Extend `tests/Infrastructure.IntegrationTests/LiteDB/ActiveEntity/LiteDbActiveEntityTransactionTests.cs` and `LiteDbActiveEntitySetOperationTests.cs` for the remaining AC-18 and AC-19 cases. Test owner contention and recovery in disposable files, including independent reopen after the child process exits. Apply the existing multi-batch rollback checks. | Yes | 2026-12-06 |

### Implementation Phase 4

**Completed on 2026-12-07.** The workload matrix, Release verification, walkthrough, and repeated repository comparisons passed.

- **GOAL-004.** Publish reproducible backend qualification results. Depends on Phase 3.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-009 | Add `benchmarks/Application.Benchmarks/ActiveEntity/`. Name the benchmark classes with the `ActiveEntity` prefix so the existing `BenchmarkSwitcher` in `benchmarks/Application.Benchmarks/Program.cs` can select them. Implement the AE-11 and AE-12 workload matrix with 10,000 rows, 100,000 rows for scaling, 25-row pages, 100-row set mutations, and 10-write transactions. Measure EF SQL and change-tracker work, LiteDB native calls and contention, and generator build and runtime cost. Run TEST-005. | Yes | 2026-12-07 |
| TASK-010 | After TASK-009, add the reproducible commands, raw result locations, and findings to the benchmark README under `benchmarks/Application.Benchmarks/ActiveEntity/`. Add the runnable maintenance-ticket walkthrough under `docs/` with the AC-10 workflows, diagnostics, and repository comparison. Update the qualification checklist with backend decisions and supporting evidence. | Yes | 2026-12-07 |

## 3. Alternatives

- **ALT-001.** Separate concrete test classes share their assertions through inheritance. A filter on provider data alone still constructs the Docker collection fixture.

## 4. Dependencies

- **DEP-001.** The pinned SDK in `global.json`, xUnit and Testcontainers, and the repository's existing SQLite, LiteDB, SQL Server, and PostgreSQL fixtures.
- **DEP-002.** BenchmarkDotNet and a single comparison host. Record database versions and image digests on that host.
- **DEP-003.** A deployment that requires upstream production support for LiteDB needs an eligible v6 package and a fresh acceptance and recovery run.

## 5. Files

- **FILE-001.** `tests/Infrastructure.IntegrationTests/ActiveEntity/ActiveEntityProviderContractTests.cs` and `tests/Infrastructure.IntegrationTests/EntityFramework/ActiveEntity/GenericEntityMergeStrategyTests.cs`.
- **FILE-002.** `tests/Domain.UnitTests/ActiveEntity/`, `src/Domain.CodeGen/`, `src/Domain/ActiveEntity/`, and affected provider test and implementation files named in Phase 3.
- **FILE-003.** The ActiveEntity benchmark directory, runner, walkthrough, and production-readiness spec named in Phase 4.

## 6. Testing

- **TEST-001.** With Docker stopped or `DOCKER_HOST` pointed at a nonexistent socket, run `dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter '(FullyQualifiedName~SqliteActiveEntityProviderContractTests|FullyQualifiedName~LiteDbActiveEntity|FullyQualifiedName~InMemoryActiveEntityProviderContractTests|FullyQualifiedName~SqliteGenericEntityMergeStrategyTests)'`. The reviewed suite has 211 cases, including 129 shared cases and 16 SQLite merge cases.
- **TEST-002.** With Docker running, run the same project with `--filter 'FullyQualifiedName~ActiveEntityProviderContractTests'` for the 215 shared cases. Run `--filter 'FullyQualifiedName~ActiveEntity'` for all 396 ActiveEntity integration cases.
- **TEST-003.** Run the Domain unit project's `FullyQualifiedName~ActiveEntity` filter and use the provider filters from TEST-001 and TEST-002. Require the existing cases and the new query and compiler cases to pass on each applicable provider.
- **TEST-004.** Run both provider lanes, EF Core Infrastructure unit tests filtered to ActiveEntity, and LiteDB ActiveEntity integration cases. Verify committed state through an independent read or file reopen.
- **TEST-005.** Run `BDK_ACTIVEENTITY_SMOKE=1 dotnet run -c Release --project benchmarks/Application.Benchmarks/Application.Benchmarks.csproj -- --filter '*ActiveEntity*' --job Dry --inProcess` and require a completed smoke run on each persistent backend. Apply the same-host, metrics, and investigation requirements from AE-13.

TEST-005 completed 55 Release Dry smoke cases across all four persistent providers, 12 EF primitive-key cases, nine generator-scale cases, three 100,000-row SQLite projection cases, and two same-host repository trials per revision on SQL Server, PostgreSQL, and SQLite. The final review added six Dry cases for SQLite key reads and a 100-row set update, plus one- and four-scope LiteDB owner measurements. The walkthrough verified a committed note, a rolled-back note, a native set update, and the typed missing-ticket result. [Commands and measurements](../../benchmarks/Application.Benchmarks/ActiveEntity/README.md) · [Walkthrough](../features-domain-activeentity.md#appendix-d-maintain-a-ticket-with-activeentity)

Phase 1 verification on 2026-12-06 passed all 96 local shared cases and 16 SQLite merge cases with `DOCKER_HOST=unix:///tmp/bdk-no-docker.sock`. The Docker-enabled ActiveEntity integration run passed all 334 cases, including 32 shared cases per provider.

Phase 2 compiler verification passed 37 tests with the Domain unit filter `FullyQualifiedName~ActiveEntity|FullyQualifiedName~TypedEntityIdClassGeneratorTests`. With Docker unavailable, 131 integration tests passed. This includes 36 shared cases on each of SQLite, LiteDB, and in-memory, 16 SQLite merge cases, and seven LiteDB query cases. The Docker-enabled `FullyQualifiedName~ActiveEntity` run passed 353 of 355 cases. SQL Server and PostgreSQL reproduced an EF translation failure in the new null distinct-key case. After the scalar-key query fix, the `FullyQualifiedName~Projection_DistinctNullKeys_RetainOneGroup` rerun passed on all five providers.

TEST-004 passed 202 Docker-free integration tests, 383 Docker-enabled ActiveEntity integration tests, and 39 Infrastructure unit tests filtered to ActiveEntity. Each provider ran 41 shared cases. The LiteDB lane verified a committed record, its outbox event, and its history after force-stopping a second writer and reopening the file. The focused recovery test passed again after moving the child-process entry point into the existing integration-test executable. The EF diagnostic run observed one visibility query, one update, and three full change-detection passes both with zero and with 1,000 unrelated tracked rows.

After the code review fixes, 395 ActiveEntity integration tests, 38 Domain unit tests, and 47 Infrastructure unit tests passed. The added coverage checks LiteDB entity factories, EF Core key aliases, inferred provider registration, and handwritten generator overloads. The repository benchmark completed six Release Dry cases across SQL Server, PostgreSQL, and SQLite with the updated fixture. Setup verified the unpaged totals and ordered projection values on each engine.

After the follow-up fixes, all 396 ActiveEntity integration tests, 211 Docker-free cases, 39 focused Domain tests, and 47 focused Infrastructure unit tests passed. The wider Docker-free run exposed a stale document-store test. `DocumentKey` trims and lowercases partition and row keys before provider access. The corrected test checks that aliases share one document and its ETag, and verifies that a distinct key retains its own payload. All 548 cases passed when the wider filter was rerun. [Document-store test](../../tests/Infrastructure.IntegrationTests/LiteDB/Storage/LiteDbDocumentAndCacheTests.cs)

The Release walkthrough, 82 smoke cases, 16 SQLite scaling cases, 36 SQLite write cases, and nine generator cases passed. The 12 repeated repository trials checked identical ordered projections across both revisions. The largest increases for the generated path were 1.41% in median time and 2.43% in allocations, within the 15% threshold. [Benchmark commands and evidence](../../benchmarks/Application.Benchmarks/ActiveEntity/README.md)

## 7. Risks & Assumptions

- **RISK-001.** A process-wide provider or native LiteDB state can leak across tests. Keep the existing collection serialization for those fixtures.
- **RISK-002.** A passing correctness suite leaves performance and recovery unqualified until the corresponding evidence is recorded.

## 8. Related Specifications / Further Reading

- [ActiveEntity production readiness](../specs/spec-activeentity-production-readiness.md)
- [Completed ActiveEntity correctness plan](./pln-refactor-activeentity-correctness-1.md)

## 9. Code review

- **Critical, fixed.** A transient failure while EF saved pending changes could leave an explicit transaction open after its owner cleared the handle. Commit now attempts rollback for any exception before confirmed completion. A failed rollback is included in the operation result. The fault tests check durable state, caller IDs, and single delegate invocation.
- **Critical, fixed.** A multi-entity workflow could receive contexts from different transaction scopes. The two-context overload now checks both opaque provider identities before opening the transaction or invoking the delegate.
- **Important, fixed.** A tracked scalar update made three full change-detection passes. The provider now detects the tracked scalar locally when taking its rollback snapshot and leaves the full scan to EF's save. The focused run observed one visibility query, one write command, and one full detection pass with both zero and 1,000 unrelated tracked rows. A veto test confirms that an unrelated pending change survives rollback.
- **Important, fixed.** Native LiteDB projection now uses the bounded entity path for a property with a member-specific deserializer. The regression verifies the same projected value as an ordinary entity read.
- **Important, fixed.** The domain-event publishing and EF outbox behaviors now log entity and error types without putting entity IDs or error messages into the publishing diagnostics. The LiteDB pipeline regression checks the publication log alongside the persisted result.
- **Important, fixed.** Key-lookup benchmarks avoid constructing unused filter branches, set-mutation benchmarks exercise the public API when selected, and the walkthrough verifies both a per-entity batch and a native set update.

The provider matrix after the transaction and projection fixes passed 209 Docker-free and 394 Docker-enabled integration tests. SQL Server, PostgreSQL, SQLite, LiteDB, and in-memory each ran 43 shared cases with no skipped cases. The focused EF Core regression ran 43 tests, and all 629 Domain unit tests passed.

The sequential run of the five `tests/*.UnitTests` projects passed 10,516 tests, with 26 expected skips in Infrastructure and no failures. The Docker-free rerun passed all 209 tests after the event-publishing diagnostic changes.

### Follow-up review disposition

- [x] Preserve LiteDB entity materialization when an `AddEntity` mapping registers a custom factory. The regression checks both registry and database configuration callbacks for paged and unpaged projections.
- [x] Detect generated signature collisions across features. The generator reports `BDKAE003` at the conflicting extension method and emits the other overloads. The compiler regression uses a source-generated numeric ID.
- **Out of scope for this PR.** Run the Docker-free ActiveEntity integration filter locally. The GitHub Actions integration work is deferred.
- [x] Complete the AE-11 and AE-12 workload matrix, including LiteDB numeric allocation, compound-order and distinct fallbacks, and reads and writes with logging enabled. Verify ordered page values in the general read workloads and record repeated same-host comparisons with the updated fixture.
- [x] Record the decision to accept the LiteDB prerelease and benchmark coverage for this feature. [Qualification status](../specs/spec-activeentity-production-readiness.md#qualification-status)

### Full implementation review follow-up

- [x] Advance the concurrency version on EF Core and in-memory set updates. The shared provider contract verifies that an older copy cannot overwrite the set update, including when a caller supplies the old version in the update set. [Shared provider contract](../../tests/Infrastructure.IntegrationTests/ActiveEntity/ActiveEntityProviderContractTests.cs)
- [x] Reject writes with the EF outbox behavior when an ambient or external transaction owns the commit. The PostgreSQL cases cover ambient and explicit enlistment with both publish timings and verify that the event stays pending. [Outbox transaction tests](../../tests/Infrastructure.IntegrationTests/ActiveEntity/PostgreSqlActiveEntityOutboxTransactionTests.cs)
- [x] Report colliding generated specification signatures as `BDKAE003` on the source property and preserve valid overloads. [Generator regression tests](../../tests/Domain.UnitTests/ActiveEntity/ActiveEntityGeneratorRegressionTests.cs)
- [x] Use one operation savepoint for a borrowed native bulk insert and release it after success or confirmed recovery. Verify cancellation, failure after the native write, and rejection of commit after a failed rollback. [EF Core bulk regression tests](../../tests/Infrastructure.UnitTests/EntityFramework/ActiveEntity/ActiveEntityBulkInsertProviderTests.cs)

The verification run passed 182 focused Domain unit tests, 124 focused Infrastructure unit tests, 267 Docker-free integration tests, and 525 integration tests with Docker. The shared suite passed 56 cases per provider, and all four PostgreSQL outbox enlistment cases passed.

Run the Docker integration suite with `dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter 'FullyQualifiedName~ActiveEntity|FullyQualifiedName~EntityBulkInsertProviderTests|FullyQualifiedName~GenericEntityMergeStrategyTests'`. For the Docker-free suite, use the TEST-001 filter and add `FullyQualifiedName~SqliteRelationalEntityBulkInsertProviderTests` as an alternative.

### Production readiness re-review

- [x] Verify that an aborted PostgreSQL transaction returns a failed commit, rolls back its staged rows, and leaves pending outbox events available for a retry. [PostgreSQL regression](../../tests/Infrastructure.IntegrationTests/ActiveEntity/PostgreSqlActiveEntityOutboxTransactionTests.cs)
- [x] Reject writes and transaction completion from an EF lifecycle callback on its write context. Verify that reads work and that a veto preserves stored state. [EF Core regression](../../tests/Infrastructure.UnitTests/EntityFramework/ActiveEntity/ActiveEntityPersistenceRegressionTests.cs)
- [x] Reject set updates that assign entity IDs. Verify selected and unselected rows on all five providers. [Shared provider contract](../../tests/Infrastructure.IntegrationTests/ActiveEntity/ActiveEntityProviderContractTests.cs)
- [x] Report `BDKAE003` when an existing query method would receive the parent-scoped call. Verify primitive and generated IDs with the compiler driver. [Generator regression](../../tests/Domain.UnitTests/ActiveEntity/ActiveEntityGeneratorRegressionTests.cs)

The 2026-12-08 run passed 185 Domain unit tests, 152 Infrastructure unit tests, 326 Docker-free integration tests, and 536 Docker-enabled integration tests. The Docker suite included 58 shared cases per provider and five PostgreSQL outbox transaction cases. The final unit run also included the EF generic repositories. The Docker-free run added `FullyQualifiedName~LiteDbGenericRepositoryTests` to the filters above.

All required feature checks passed for the agreed configuration. The readiness decision accepts the tested LiteDB prerelease and existing benchmark evidence. GitHub Actions integration remains a separate follow-up.
