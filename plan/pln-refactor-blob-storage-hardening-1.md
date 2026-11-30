---
goal: Canonicalize blob keys and qualify EF Blob Storage hardening
version: '1.0'
date_created: 2026-11-30
last_updated: 2026-11-30
owner: bITdevKit maintainers
status: 'Completed'
tags: [refactor, storage, blobs, entity-framework, dimensions]
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-brightgreen)

Establish case-insensitive, trimmed keys across Blob Storage and Document Storage providers. Qualify EF Blob Storage paging, retention, commit acknowledgement, and inline reads against the reliability changes already in 10.0.135. The checkout is on `t3/normalize-blob-keys`, branched from `main` at `cec00f4ed`. The inherited reliability commit is `37851ab39`.

## 1. Requirements & Constraints

- **REQ-001**. Apply the same blob key rule in every provider, including in-memory, EF, Azure, and filesystem. Canonicalize each container, name, and listing prefix with `value?.Trim().ToLowerInvariant()`. Preserve null and interior whitespace. Normalize before validation, equality, hashing, persistence, cache lookup, and continuation-token query hashing. Return canonical keys in operation results.
- **REQ-002**. Keep dimension names case-insensitive under their existing ASCII rules. Reject names that differ only by case in one collection. Preserve original spelling in snapshots and preserve case-sensitive dimension string values. Use the canonical blob container for the EF dimension dictionary scope.
- **REQ-003**. Preserve `(Name, NameHash)` keyset ordering under the active database collation. Adopt an index-ordered probe only where real-engine tests show the same results and first and deep pages cost no more in the common case.
- **REQ-004**. Advance retention by the original `(ExpiresAt, Id)` cursor. Count each blocked blob once per sweep, detach failed candidate state, and let the next sweep reconsider it. Isolate SQL Server candidate reads from concurrent deletes while preserving caller-owned transactions and the live mutation checks.
- **REQ-005**. A lost commit acknowledgement on upload or property mutation returns `BlobStoreIndeterminateOperationError` and prevents retry. Verify inserts, overwrites, expired-row replacements, and batch items. Preserve successful deletion of an already absent key.
- **REQ-006**. Stress the one-chunk SQL Server read with 16 readers and one writer for 60 seconds with `READ_COMMITTED_SNAPSHOT` off and on. Require a reproduced mismatch before changing the read path.
- **REQ-007**. Apply the same whitespace and invariant casing rule to Document Storage partition and row keys, including prefix, suffix, and FilterModel operands.
- **CON-001**. Use the pinned .NET SDK, EF packages, and test dependencies. Run top-level builds and tests sequentially. Use xUnit and Shouldly. Give every new public or protected member XML documentation with an `<example>`.
- **CON-002**. Make one commit per accepted change with its regression or qualification tests and the relevant edits to the Blob Storage guide and unreleased changelog. Run regressions first and record their baseline results. Keep existing assertions unless they pin the old contract. Describe deliberate changes to those tests in the commit body.
- **CON-003**. Keep the dashboard read-only for the source audit. Limit the EF reliability phases to Blob Storage. PostgreSQL and SQLite lock classification stays outside this work. In-memory, Azure, and filesystem providers keep their existing unsupported Dimensions contract.
- **CON-004**. Qualify the Blob Storage and Document Storage key contracts using freshly provisioned stores and test fixtures. Run the paging benchmarks after implementing and testing the reliability phases.
- **GUD-001**. Record measurements, repetition counts, and engine settings in this plan under the relevant phase. Keep raw logs and plans in a local `artifacts/blob-storage-hardening/` directory. Use disposable databases and input data. Mark unavailable or inconclusive evidence as such.

## 2. Implementation Steps

### Implementation Phase 1

- GOAL-001. Apply canonical blob and document identity and preserve the existing dimension-name contract. Commit as `fix(storage): normalize blob and document keys`.

Run TASK-001 before TASK-002 and TASK-003. Run TASK-004 and TASK-005 after both model changes, then complete TASK-006.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-001 | Confirm `git status --porcelain=v1 -b` and the branch base. Add and run TEST-001 through TEST-004 on the starting revision. Record failing assertions and expected baseline passes for existing dimension-name behavior. | Done | 2026-11-30 |
| TASK-002 | In FILE-001 add `public static string Normalize(string value) => value?.Trim().ToLowerInvariant();` with an XML example. Use private backing fields for the two `BlobKey` init accessors. Keep the constructor assignments through those accessors so construction, object initializers, and `with` use the same normalization. Preserve record equality over the stored fields. Apply the same function in `BlobQuery.Container` and `Prefix` init accessors. Keep `BlobQuery` a class. In FILE-002 have validation and token hashing consume these values. Treat a normalized empty prefix as a full scan under the current approval policy. | Done | 2026-11-30 |
| TASK-003 | In FILE-003 canonicalize the `BlobFilterScope` container and prefix before `BlobFilterQuery.Prepare` validates, builds, or hashes the query. Preserve the positional record's constructor, init properties, and deconstruction. Preserve the filter scope's null-prefix and empty-prefix validation. In `ParseLeaf` read string or JSON string operands for the supported `Container` and `Name` operators, normalize them before key length and emptiness checks, and store the normalized operand in the criterion. In FILE-009 verify `MatchBlobKey` and the owner scope hash consume those prepared values. Apply the same rule in FILE-020 using the existing `DocumentKey` record and the shared FilterModel operand parser. | Done | 2026-11-30 |
| TASK-004 | Audit FILE-004 through FILE-009 and the call sites listed in CHECK-006. Route raw blob identifiers through the model that owns them. Issue logical continuation positions from canonical listing keys. Keep provider-owned opaque positions opaque. In `DeleteByPrefixAsync` use the built query values for both guarded enumeration and the result. Preserve copy and move conditions and prove that moving a key to an equivalent key on the same client retains the source. In `BlobDimensionNameResolver` verify normalized scope on every read and write before cache key creation, scope digest, and persisted identity comparison. Keep `BlobDimensionValues.CanonicalizeName` and its case-insensitive snapshot rules. | Done | 2026-11-30 |
| TASK-005 | Preserve provider-specific validation and storage requirements. Verify canonical keys in the in-memory dictionary and ordinal listing, EF point and batch hashes, Azure SDK names, filesystem path hashes, and catalogs. Where a catalog's database `DISTINCT` collapses two different canonical keys, use the existing hash identity to preserve both and retain ordinal result ordering. | Done | 2026-11-30 |
| TASK-006 | Adapt tests that intentionally distinguish case variants as described in TEST-005. In FILE-018 describe case-insensitive, trimmed container names, blob names, and listing prefixes as feature rules for all providers. Show that `new BlobKey(" Reports ", " Q1.PDF ")` reads back as `reports/q1.pdf`. Describe canonical dimension scopes and add an unreleased feature entry in FILE-019. Run CHECK-002, CHECK-003, CHECK-005, and CHECK-006 before committing. | Done | 2026-11-30 |

#### Key normalization evidence

Commit `b00e474e4` applies the same casing and whitespace rule to blob and document key models. The blob baseline produced seven failures covering key identity, query fields, equivalent point lookup, FilterModel continuation, native continuation, prefix cleanup, and moves. The Document Storage baseline produced four failures covering key identity, provider lookup, native query hashing, and FilterModel preparation. The relational tests verified one owner row with canonical hashes and one canonical Dimension dictionary scope on all three engines.

Existing test adjustments preserve these assertions.

- `DeleteByPrefixAsync_CaseDistinctContainers_DeletesOnlyRequestedContainer` became `DeleteByPrefixAsync_DistinctContainers_DeletesOnlyRequestedContainer`. Composed and decomposed spellings keep separate exact identities even when the database equates them. Cleanup through an alias still leaves the other container intact.
- `ListPageAsync_CollationTies_ReturnsEveryKeyOnce` uses composed and decomposed Unicode names in place of variants that now normalize to one key. The test verifies actual database equality on the SQL Server linguistic fixture and still checks an unfiltered, prefix-bound, and Dimension-filtered traversal.
- `ListContainersAsync_WithMixedCaseAndPunctuation_ReturnsOrdinalOrder` expects canonical ordinal order and verifies both alias collapse and separation of different canonical strings.
- `ListContainersAsync_AfterUploads_ReturnsDistinctOrdinalContainerNames`, `ListPageAsync_WithContinuationToken_PagesAndBindsTokenToQuery`, and `Prepare_MixedNestedCriteria_BindsNormalizedTypedQueryToContinuation` now exercise aliases while retaining their catalog, query, and continuation assertions.
- `MoveToAsync_WithSameClientAndKey_IsSuccessfulNoOp` uses an equivalent destination spelling. `DeleteByPrefixAsync_DryRunAndDeleteRespectPrefix` uses padded mixed-case input. `DeleteByPrefixAsync_WithoutPrefixAndApproval_ReturnsQueryTooBroad` also checks a whitespace-only prefix. `DocumentQueryHash_WithEquivalentQueries_ShouldReturnSameHash` uses different spellings of the same query.

### Implementation Phase 2

- GOAL-002. Qualify index-ordered native paging after Phase 1. Commit as `perf(storage): avoid blob paging sorts` if the correctness and cost gates pass. Otherwise retain the current ordering and commit the regression coverage and recorded decision as `test(storage): qualify blob paging`.

Run TASK-007 through TASK-010 in order. Capture baseline SQL, plans, and timings before editing the provider.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-007 | Run TEST-006 first. Prove with a parameterized comparison of the real name collation that the SQL Server fixture equates two different canonical strings. Try NFC and NFD spellings of `é` and fullwidth variants, and record the pair that actually compares equal. Preserve pooled, binary, PostgreSQL, and SQLite controls. Record that the inherited tuple order already passes the no-skip test where applicable. Capture the baseline sort and cost as the performance regression. | Done | 2026-11-30 |
| TASK-008 | In FILE-007 prototype the native `ListPageAsync(BlobQuery)` seek as `Name >= anchor` plus `(Name > anchor OR NameHash > anchorHash)` under the same collation. Compute the anchor hash from the issued canonical token name. Inspect real generated SQL for a plain range on `Name`. Preserve the tuple predicate on engines where the range form fails to translate or does not preserve results. Keep FILE-009's FilterModel sort, including descending order and its seek tuple. Use it as a correctness control. | Done | 2026-11-30 |
| TASK-009 | Prototype a bounded `ORDER BY Name` window for the common prefix case without a Dimension filter. Compare the downstream ASCII and neighbor check with a database collation check over the bounded window. On a tie, use the distinct probe names in a database `Contains` filter over the same eligible rows. Order by `Name, NameHash` before applying the limit so a matching group can contribute rows beyond the first probe. Gate a production port on the common-case cost and an adversarial boundary-group test. | Done | 2026-11-30 |
| TASK-010 | Use FILE-017 to measure the post-Phase-1 tuple baseline and the candidate per the protocol below. Keep the probe only on profiles that pass TEST-006 and the cost gate. Record plans, logical reads or engine equivalents, latency, and the selected query per engine. Summarize the measured SQL Server paging cost in FILE-018 and FILE-019. | Done | 2026-11-30 |

Use the repository's Blob Dimensions seed at 10,000, 100,000, and 1,000,000 owners. At each size select one canonical ASCII prefix with at least 6,000 matches. If the standard seed does not supply that shape, add a deterministic prefix to the same disposable seeding path. Use `Take = 50`. Measure the first page and the page after the anchor at 90% of matching names. Select the anchor outside the timed query and use the same logical anchor in both versions. Run SQL Server, PostgreSQL, and SQLite separately. Record the exact engine version and column/index collations. The SQL Server fixture currently defaults to 2022. Use a SQL Server 2019 fixture with `SQL_Latin1_General_CP1_CI_AS` for a direct comparison to the downstream result and identify any run on a different version.

Warm each query with 20 calls. Alternate baseline and candidate in five runs of 100 measured calls per query shape, same host and seed. Capture SQL Server actual plans and `SET STATISTICS IO` per statement, PostgreSQL `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`, and SQLite `EXPLAIN QUERY PLAN` and statement work counters where available. Include extra tie queries in cost. Append one evidence row to this phase per engine, collation, row count, and page position. Include match count, command count, p50 and p95 in milliseconds, observed I/O or engine work counters from the plan capture, plan operators, and the raw artifact path. For the common case, keep the candidate only when pooled p50 and p95 and the engine's comparable I/O counters are at or below baseline for both positions. Record the downstream 5 ms and 33 ms figures as reported measurements, with their separate 6,000-match workload.

#### Paging evidence

Keep the tuple query on all three engines. The `Take = 1` tuple regression returns every key when two different canonical strings compare equal under SQL Server's collation. Binary SQL Server, PostgreSQL, and SQLite served as controls for the Unicode pair. The SQL Server linguistic fixture also equates `key/ab` and `key/a\0b`. Both names are ASCII and differ under ordinal ignore-case, so the neighbor check misses this tie. The production query returns both keys in hash order.

The benchmark reuses the repository's EF qualification context and population sizes. A dedicated metadata-only seed puts 6,000 matching ASCII names in one container at every size. The deep cursor starts at 90% of those matches. The baseline sorts by `Name, NameHash`. Both probes use `Name >= anchor` on the deep page. The neighbor probe checks the bounded Name-ordered page in memory. The database probe groups the bounded window under the database's collation. Each measured page used one command and returned the expected 50 rows plus its lookahead.

The downstream project reported about 5 ms for Name-only ordering and 33 ms for Name-and-hash ordering on its separate 6,000-match SQL Server 2019 workload.

The neighbor probe met the cost gate on SQL Server and the SQLite BINARY fixture. It failed the correctness gate on SQL Server. PostgreSQL's 100,000-row first-page p95 rose from 0.992 to 1.006 ms. The SQLite BINARY fixture gained 0.030 to 0.054 ms at p50. The provider accepts deployments with other collations, so the BINARY result alone does not qualify a SQLite production path.

| Engine | Owners | Page | p50 ms, tuple → neighbor | p95 ms, tuple → neighbor | Work, tuple → neighbor |
| --- | ---: | --- | ---: | ---: | ---: |
| SQL Server | 10,000 | First | 10.070 → 1.208 | 12.009 → 1.877 | 534 → 170 |
| SQL Server | 10,000 | Deep | 5.221 → 1.173 | 6.382 → 1.501 | 534 → 173 |
| SQL Server | 100,000 | First | 30.076 → 1.069 | 33.925 → 1.381 | 18,707 → 170 |
| SQL Server | 100,000 | Deep | 27.543 → 1.111 | 32.117 → 1.335 | 18,707 → 173 |
| SQL Server | 1,000,000 | First | 31.311 → 29.813 | 35.137 → 34.548 | 24,709 → 24,709 |
| SQL Server | 1,000,000 | Deep | 27.497 → 11.144 | 31.314 → 13.409 | 24,709 → 2,716 |
| PostgreSQL | 10,000 | First | 1.073 → 1.023 | 1.284 → 1.278 | 4 → 4 |
| PostgreSQL | 10,000 | Deep | 2.144 → 1.011 | 3.278 → 1.366 | 210 → 5 |
| PostgreSQL | 100,000 | First | 0.898 → 0.872 | 0.992 → 1.006 | 5 → 5 |
| PostgreSQL | 100,000 | Deep | 1.950 → 0.921 | 2.228 → 1.070 | 211 → 6 |
| PostgreSQL | 1,000,000 | First | 2.965 → 2.781 | 3.775 → 3.272 | 399 → 399 |
| PostgreSQL | 1,000,000 | Deep | 2.340 → 1.493 | 2.830 → 1.754 | 399 → 194 |
| SQLite | 10,000 | First | 0.406 → 0.376 | 0.446 → 0.417 | 2,643 → 1,239 |
| SQLite | 10,000 | Deep | 0.452 → 0.422 | 0.500 → 0.488 | 2,768 → 1,360 |
| SQLite | 100,000 | First | 0.393 → 0.339 | 0.520 → 0.469 | 2,643 → 1,239 |
| SQLite | 100,000 | Deep | 0.358 → 0.326 | 0.417 → 0.383 | 2,768 → 1,360 |
| SQLite | 1,000,000 | First | 0.321 → 0.291 | 0.355 → 0.325 | 2,643 → 1,239 |
| SQLite | 1,000,000 | Deep | 0.355 → 0.324 | 0.388 → 0.358 | 2,768 → 1,360 |

The neighbor probe used index seeks and lookups on SQL Server. The million-row plans still sorted. PostgreSQL used index scans at 10,000 and 100,000 rows and bitmap scans with sorts at one million. SQLite removed the temporary ordering B-tree and used the container and name index at all sizes.

The database probe improved at 100,000 rows on SQL Server. Its 10,000-row deep page and both 1,000,000-row pages regressed. PostgreSQL's first page and both SQLite pages missed the gate.

| Engine | Owners | Page | p50 ms, tuple → probe | p95 ms, tuple → probe | Work, tuple → probe |
| --- | ---: | --- | ---: | ---: | ---: |
| SQL Server | 10,000 | First | 9.011 → 7.572 | 10.317 → 8.307 | 534 → 8,399 |
| SQL Server | 10,000 | Deep | 5.267 → 7.339 | 6.172 → 7.940 | 534 → 8,558 |
| SQL Server | 100,000 | First | 29.381 → 7.865 | 31.991 → 8.965 | 18,707 → 8,399 |
| SQL Server | 100,000 | Deep | 25.869 → 7.681 | 30.012 → 8.457 | 18,707 → 8,558 |
| SQL Server | 1,000,000 | First | 30.949 → 366.144 | 36.716 → 439.820 | 24,709 → 3,626,535 |
| SQL Server | 1,000,000 | Deep | 27.405 → 173.250 | 31.024 → 203.112 | 24,709 → 540,159 |
| PostgreSQL | 10,000 | First | 1.100 → 1.281 | 1.818 → 1.609 | 4 → 8 |
| PostgreSQL | 10,000 | Deep | 2.103 → 1.192 | 2.781 → 1.488 | 210 → 10 |
| PostgreSQL | 100,000 | First | 0.914 → 1.035 | 1.022 → 1.202 | 5 → 10 |
| PostgreSQL | 100,000 | Deep | 1.940 → 1.122 | 2.154 → 1.306 | 211 → 12 |
| PostgreSQL | 1,000,000 | First | 3.000 → 4.365 | 3.733 → 5.270 | 399 → 798 |
| PostgreSQL | 1,000,000 | Deep | 2.357 → 2.183 | 2.823 → 2.605 | 399 → 388 |
| SQLite | 10,000 | First | 0.419 → 0.548 | 0.484 → 0.642 | 2,643 → 3,512 |
| SQLite | 10,000 | Deep | 0.462 → 0.603 | 0.495 → 0.658 | 2,768 → 3,752 |
| SQLite | 100,000 | First | 0.376 → 0.493 | 0.510 → 0.636 | 2,643 → 3,512 |
| SQLite | 100,000 | Deep | 0.365 → 0.493 | 0.451 → 0.561 | 2,768 → 3,752 |
| SQLite | 1,000,000 | First | 0.322 → 0.433 | 0.354 → 0.476 | 2,643 → 3,512 |
| SQLite | 1,000,000 | Deep | 0.360 → 0.485 | 0.406 → 0.539 | 2,768 → 3,752 |

The work column uses the separate actual-plan capture for each case.

- SQL Server 2019 `15.00.4445`, `SQL_Latin1_General_CP1_CI_AS`. The counts are logical reads. At 10,000 rows the tuple plan used a clustered scan, sort, and Top. At larger sizes it used index seeks, lookups, and a sort. The probe used the `(Container, Name)` index and emitted the direct deep-page name range. Its million-row first page added parallel joins and a stream aggregate and drove up reads.
- PostgreSQL `16.10`, `en_US.utf8`. The counts are root shared hits and reads plus temporary blocks read. The 10,000-row first tuple plan used an index scan and incremental sort. The deep probe used an index scan and aggregate. Both million-row first-page plans used bitmap scans and sorts, and the probe added an aggregate.
- SQLite `3.53.3`, `BINARY`. The counts are SQLite VM steps. Both variants used the `(Container, Name)` index. The tuple plan used a temporary B-tree for the last order term. The probe added a list subquery and repeated the bounded scan. At one million rows the first page used 10 versus 19 pager cache hits, and the deep page used 11 versus 21. All four captures recorded zero pager misses.

Captured XML, JSON, SQLite plans, and counters are in `artifacts/blob-storage-hardening/paging-final/<engine>/plans` and `artifacts/blob-storage-hardening/paging-neighbor/<engine>/plans`. Each engine's `results.json` contains its case timings. Run both comparisons from the repository root.

```powershell
dotnet run -c Release --project benchmarks/Application.Benchmarks -- --blob-paging-qualification --output artifacts/blob-storage-hardening/paging-final
dotnet run -c Release --project benchmarks/Application.Benchmarks -- --blob-paging-qualification --tie-check neighbor --output artifacts/blob-storage-hardening/paging-neighbor
```

The downstream report measured about 5 ms versus 33 ms at 6,000 matches on SQL Server 2019. Those figures describe its separate workload.

### Implementation Phase 3

- GOAL-003. Keep retention progressing past blocked candidates and prevent the SQL Server discovery read from becoming a deadlock victim of the sweep. Begin after Phase 1. Commit as `fix(storage): isolate blob retention reads` if a production fix is required, or `test(storage): qualify blob retention` if the baseline meets both requirements.

Record TEST-007 and TEST-008 baselines before changing skip or discovery behavior. Run TASK-014 after TASK-012 and TASK-013.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-011 | In FILE-015 extend the oldest-candidate regression to batch sizes 1 and 3 and inject a repeatable timeout at deletion with a `SaveChangesInterceptor`. Count attempts by candidate and inspect change tracker state at the next save. Run SQL Server and PostgreSQL before changes. Keep the SQLite fixture and its current lock-specific expectations. Use TEST-007 to distinguish surviving protections in `37851ab39` from a remaining defect. | Done | 2026-11-30 |
| TASK-012 | In FILE-007 and FILE-008 check skip paths for unavailable lease, vanished or changed row, concurrency exception, and transient SQL error. Preserve the original cursor before per-item work. Roll back each failed owned mutation and detach the skipped owner before any later save. Keep related tracked entries from being saved by a later candidate. Keep the lease compare-and-set on the candidate version and check the due cutoff on the committed owner before deletion. Use TEST-007 to reject repeated attempts, accidental success counts, and leaked changes. | Done | 2026-11-30 |
| TASK-013 | Add TEST-008 using two independent SQL Server sweepers, 12 committed due blobs, `BatchSize = 5`, and a start barrier. Run ten baseline sweeper pairs against fresh rows and record failures, including SQL error 1205 and the command phase. Check PostgreSQL and SQLite overlap on their own fixtures before choosing the fix. If the SQL Server baseline race does not surface, use a controlled blocking writer to distinguish locking reads and record the race as unobserved. Add a short `ReadUncommitted` transaction around SQL Server `ReadExpiredCandidatesAsync` only when no EF local, enlisted, or ambient transaction owns the read. Use the execution strategy for the read-only owned transaction and dispose it before candidate mutation. Treat the read as discovery. Validate lease availability, committed expiry, and version under mutation authority. | Done | 2026-11-30 |
| TASK-014 | Run ten consecutive fresh SQL Server sweeper pairs after the change. Keep PostgreSQL's ordinary MVCC candidate read if the same overlap proof succeeds. It reads a snapshot without taking row locks that block deletes, and `SKIP LOCKED` would omit candidates from skip counts. Keep SQLite's existing candidate read and classification unless the requested regression demonstrates a shared defect. Record run counts, isolation and transaction ownership, and any engine-specific differences. Update FILE-018 and FILE-019 and run CHECK-003 and CHECK-004. | Done | 2026-11-30 |

Test the SQL Server caller-owned read branch independently of the write transaction. Verify that the read adds no transaction and leaves the caller's transaction active. A discovery read can observe stale or uncommitted data. A later sweep can revisit candidates missed by discovery, and a candidate whose current version or expiry changed must not be deleted. [SQL Server transaction isolation](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-transaction-isolation-level-transact-sql) [PostgreSQL transaction isolation](https://www.postgresql.org/docs/16/transaction-iso.html) [PostgreSQL SELECT locking clauses](https://www.postgresql.org/docs/16/sql-select.html)

#### Retention evidence

Ten baseline SQL Server sweeper pairs completed without reproducing error 1205. The controlled writer test reproduced the underlying read contention with the original reader from `b00e474e4` and RCSI forced off. The old read waited for the writer before reaching the lease. With `3054b187f`, discovery reached the lease with the writer lock held and used Read Uncommitted only for the owned read. An empty discovery under a caller-owned transaction left that transaction active. A candidate whose expiry moved past the cutoff survived and counted as one skip. Batch sizes 1 and 3 confirmed that SQL Server and PostgreSQL already detached the oldest failed candidate. PostgreSQL kept its ordinary discovery read after its overlap case passed, and SQLite retained its existing write-lock handling.

The pre-existing EF in-memory sweep test caught an attempt to attach a second instance of an already tracked row. Commit `ce0979dee` leaves normal discovery tracked and uses untracked candidates only for the owned SQL Server discovery transaction. The original regression then passed. The initial post-change runs completed 30 SQL Server sweeper pairs, ten in each of three test invocations.

`SweepExpiredAsync_BlockedOldestCandidate_AdvancesAndDefers` now covers batch sizes one and three on SQL Server and PostgreSQL. It verifies one attempt, one skip, and detachment before the next save. SQLite retains its batch-of-one control.

The rediscovery regression moves the oldest PostgreSQL candidate's expiry forward after its failed attempt. The sweep reads it again in a later batch. The original duplicate-skip branch left that row tracked during the next save and failed the regression. After the fix, the sweep detaches the repeated ID before the next save and counts the original skip once.

Ten consecutive `dotnet test` invocations on the final code passed. Each invocation ran ten SQL Server sweeper pairs and one pair each on PostgreSQL and SQLite. The final sequence covered 100 SQL Server pairs, with no unexpected errors. A separate ten-invocation sequence also passed before the rediscovery fix. Logs are in `artifacts/blob-storage-hardening/final-verification/sweep-*.log` and `artifacts/blob-storage-hardening/sweep-repetitions/`.

### Implementation Phase 4

- GOAL-004. Preserve the outcome of versioned mutations when commit acknowledgement is lost. Begin after Phase 3. Commit as `fix(storage): preserve blob commit outcomes`.

Run TASK-015 through TASK-017 in order.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-015 | Extend FILE-015 with TEST-009 using FILE-016's `CommitFault`. Arm the one-shot exception only after setup commits. Run with `RetryBlobStoreClientBehavior` configured for three attempts and zero backoff. Reproduce the plain property update replay and record baseline results for insert, overwrite, expired replacement, batch item, and delete. Keep the existing test for a pre-commit failure followed by a successful retry. | Done | 2026-11-30 |
| TASK-016 | In `UpdatePropertiesAsync` in FILE-007 call `CommitBlobMutationAsync` from FILE-010 and wrap any failed result in the existing typed return. Return the indeterminate outcome directly without entering transient retry or compensation. Keep the helper on all `UploadAsync` branches and the dimension-aware update path. Confirm that FILE-011's `UploadManyAsync` dispatch preserves each item's outcome and does not replay the entire batch. | Done | 2026-11-30 |
| TASK-017 | At the absent-row branch of `DeleteAsync`, document why the retry succeeds while the key remains absent. Verify a commit-after-delete timeout followed by a successful absent-row retry on each engine. Count one physical delete and prove any conditional replay continues to honor the ETag if a different version exists. Keep the documented distinction between an absent-row retry and a replay that races with a new writer. Update FILE-018 and FILE-019 with the observed behaviour and run CHECK-003. | Done | 2026-11-30 |

#### Commit acknowledgement evidence

The plain properties update red test failed on SQL Server, PostgreSQL, and SQLite with the original commit path. Commit `10aa67f5f` makes all three return an indeterminate outcome after one commit attempt. A fresh read finds the updated metadata. Insert, overwrite, expired-row replacement, and batch item tests verified the existing indeterminate path with the retry behavior configured for three attempts. Delete retried successfully against an absent key with one physical delete. A stale ETag still protects a replacement.

`UploadAsync_LostCommitAcknowledgement_ReturnsIndeterminateWithoutRetry` now allows three attempts to match the other acknowledgement tests. It still checks both the indeterminate result and a successful retry after a pre-commit failure.

### Implementation Phase 5

- GOAL-005. Determine whether the current one-chunk SQL Server point read needs a change. Begin after Phase 4. Commit the proof as `test(storage): stress inline blob reads` if the runs pass, or the correction and evidence as `fix(storage): stabilize inline blob reads` if they fail.

Run TASK-018 through TASK-020 in order.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-018 | Add TEST-010 to FILE-015. Extend FILE-016 only as needed for disposable SQL Server database settings and a chunk size of 1,024 bytes. Verify the RCSI setting in `sys.databases` before each case. Test the real `DownloadAsync` path, which on the baseline calls `ReadWithStableOwnerAsync` for an owned Repeatable Read transaction and uses row hints or snapshot visibility under a caller transaction. Keep the existing ambient and multi-chunk tests. | Done | 2026-11-30 |
| TASK-019 | Run the 60-second test under each RCSI setting. If no mismatch occurs, keep TEST-010 opt-in via `BDK_BLOB_INLINE_STRESS=1` and record attempt counts, completed reads and writes, and residual risk in the guide. If a mismatch occurs, reproduce it against the failing path and use the lowest-cost correction that passes both cases. Prefer a statement-scoped lock or stable snapshot if it preserves the caller's transaction semantics. A hash-check fallback must re-read metadata and bytes together, retry once, and return an integrity error on a second mismatch. | Done | 2026-11-30 |
| TASK-020 | When a production change is needed, run the existing single-reader and 16-reader small-read benchmarks from FILE-017 before and after, including the existing 10 KiB case and a 1 KiB case. Report latency and query count per operation and rerun TEST-010 under both settings. Update FILE-018 and FILE-019 with the decision and actual evidence. | Done | 2026-11-30 |

#### Inline read evidence

Commit `75f3bf3ac` adds the opt-in proof. SQL Server 2022 version `16.00.4185` ran one writer and 16 readers for 60 seconds per setting.

| READ_COMMITTED_SNAPSHOT | Runs | Writes | Completed reads | Fewest reads per reader | Hash mismatches | Transient failures |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Off | 1 | 4,915 | 110,230 | 6,845 | 0 | 0 |
| On | 1 | 5,160 | 113,946 | 7,076 | 0 | 0 |

Keep the existing stable-owner point-read query. The bounded stress test covers the exercised SQL Server point-read workload. The separately compiled batch download query falls outside this proof. The small-read benchmark comparison was conditional on a query correction.

### Implementation Phase 6

- GOAL-006. Verify the completed series and record the evidence in the plan and final report. Begin after all preceding phases.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-021 | Run CHECK-001 through CHECK-007 in order. Mark the applicable phase rows Done with their dates. Record commit SHAs, red and green outcomes, existing tests updated and why, per-engine first and deep page evidence, sweep and read repetitions, and every decision to retain the baseline or decline an engine-specific port. Report unavailable evidence explicitly and leave its qualification open. | Done | 2026-11-30 |

#### Verification evidence

- `dotnet build bITdevKit.slnx --no-restore --nologo -m:6 /p:UseSharedCompilation=false` succeeded with zero errors and warnings.
- The focused Application run passed 574 Blob and Document Storage unit tests.
- The final integration run passed 352 tests across the three EF Blob contract suites, Blob reliability, Azure Blob and Azurite, and Document Storage concurrency contracts for all three EF engines. A separate run passed 14 LiteDB Document Storage concurrency tests. The ordinary run skipped the opt-in inline stress theory. The separate opt-in run passed both 60-second cases.
- Focused Infrastructure tests passed 224 cases covering EF Blob, filesystem Blob and Document, and Dimension behavior. Presentation passed 54 endpoint tests.
- The source audit traced key, query, continuation, transfer, file, job, HTTP, dashboard, and MCP call sites. Provider hashing and lookup use the shared key, query, or prepared FilterModel values. The native token model normalizes logical positions and preserves opaque provider state. The audit outputs are in `artifacts/blob-storage-hardening/key-call-sites.txt` and `storage-key-consumers.txt`.

## 3. Alternatives

- **ALT-001**. Normalizing inside each provider would leave application-level record equality, cache identity, and continuation query hashing dependent on the caller's spelling. Normalize in the shared blob models.
- **ALT-002**. Applying a forced binary collation or adding a new composite index changes supported ordering or deployed schema. Prefer the existing index and qualify the conditional probe against the tuple baseline.
- **ALT-003**. Locking PostgreSQL discovery with `FOR UPDATE SKIP LOCKED` changes which candidates the sweep sees and can count. Keep ordinary discovery unless the engine evidence warrants a change that preserves the contract.
- **ALT-004**. Replaying a versioned mutation after lost acknowledgement can turn a committed write into a false conflict. Use the existing indeterminate result for that outcome.

## 4. Dependencies

- **DEP-001**. Start at `cec00f4ed` with SDK `10.0.404`, EF Core `10.0.15`, Npgsql EF `10.0.4`, and SqlClient `7.1.2` as pinned in `global.json` and `Directory.Packages.props`.
- **DEP-002**. Use the existing Testcontainers SQL Server and PostgreSQL fixtures and the SQLite file fixture. Use a disposable SQL Server database with permission to switch and verify RCSI. Record the configured engine image and actual server version.
- **DEP-003**. Reuse the qualification seed, command capture, and plan export in FILE-017. Scope SQL Server 2019 qualification to an owned instance or container. Report a missing 2019 fixture separately from runs on the repository default.

## 5. Files

- **FILE-001**. `src/Application.Storage/Blobs/Models/BlobKey.cs` and `BlobQuery.cs`.
- **FILE-002**. `src/Application.Storage/Blobs/Queries/BlobQueryBuilder.cs`, `BlobQueryValidator.cs`, `BlobQueryHash.cs`, `BlobContinuationTokenSerializer.cs`, and `BlobEnumerationExtensions.cs`.
- **FILE-003**. `src/Application.Storage/Blobs/Queries/BlobFilterQuery.cs` contains both `BlobFilterScope` and `BlobFilterQuery.Prepare`. Audit its shared dependency `src/Application.Storage/StorageFilterQuery.cs`.
- **FILE-004**. Audit `src/Application.Storage/Blobs/Transfers/BlobTransferStorageExtensions.cs`, `Files/BlobFileStorageExtensions.cs`, `Retention/BlobRetentionSweepResult.cs`, `InMemory/InMemoryBlobStoreProvider.cs`, `Dimensions/BlobDimensions.cs`, and `Dimensions/BlobDimensionValues.cs`.
- **FILE-005**. Audit `src/Application.Storage/Blobs/Diagnostics/BlobStorageDiagnosticsService.cs` and `BlobStorageMcpHandler.cs`, `src/Application.Storage.Jobs/Blobs/BlobDeletePrefixMaintenanceJob.cs`, and `src/Presentation.Web.Storage/Blobs/` endpoints and dashboard. MCP diagnostic `name` selects a registered client.
- **FILE-006**. Audit `src/Infrastructure.Azure.Storage/Blobs/AzureBlobStoreProvider.cs` and `AzureBlobStoreBackend.cs`, and `src/Infrastructure.FileSystem/Blobs/FileSystemBlobStoreProvider.cs`.
- **FILE-007**. `src/Infrastructure.EntityFramework/Storage/Blobs/EntityFrameworkBlobStoreProvider.cs`. At the base, the catalog starts near line 175, native listing near 748, deletion near 844, retention near 941, and the inline read guard near 1529.
- **FILE-008**. `src/Infrastructure.EntityFramework/Storage/Blobs/EntityFrameworkBlobStoreProvider.Retention.cs`, specifically `ReadExpiredCandidatesAsync`.
- **FILE-009**. `src/Infrastructure.EntityFramework/Storage/Blobs/EntityFrameworkBlobStoreProvider.Filter.cs` and `Dimensions/BlobDimensionNameResolver.cs`, `BlobDimensionNameCache.cs`, and `BlobDimensionQueryTranslator.cs`.
- **FILE-010**. `src/Infrastructure.EntityFramework/Storage/Blobs/EntityFrameworkBlobStoreProvider.Dimensions.cs` owns `CommitBlobMutationAsync`. Check `Entities/StorageBlob.cs` for index and concurrency mappings.
- **FILE-011**. `src/Application.Storage/Blobs/Behaviors/RetryBlobStoreClientBehavior.cs`, `BlobUploadBatchExecutor.cs`, and `BlobStoreClient.cs`.
- **FILE-012**. `tests/Application.UnitTests/Storage/Blobs/BlobStorageModelTests.cs`, `BlobFilterQueryTests.cs`, `BlobDimensionsTests.cs`, and `BlobDimensionsQueryTests.cs`.
- **FILE-013**. `tests/Application.UnitTests/Storage/Blobs/BlobStoreProviderContractTests.cs`. In-memory inherits it directly. EF, Azure, and filesystem test projects use the same contract.
- **FILE-014**. `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Blobs/EntityFrameworkBlobStoreProviderContractTestsBase.cs` and its SQL Server, PostgreSQL, and SQLite subclasses.
- **FILE-015**. `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Blobs/EntityFrameworkBlobReliabilityTests.cs`.
- **FILE-016**. `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/StorageReliabilityDatabase.cs` and its `CommitFault` interceptor.
- **FILE-017**. `benchmarks/Application.Benchmarks/` contains `BlobDimensionsQualification.cs`, `StorageDimensionsQualification.Plans.cs`, and `STORAGE-DIMENSIONS.md` for seed and plan capture. Small reads use `BlobStorageEfSqlServerSequentialReadBenchmarks.cs`, `BlobStorageEfSqlServerParallelReadBenchmarks.cs`, and `BlobStorageEfSqlServerReadBenchmarkEnvironment.cs`.
- **FILE-018**. `docs/features-storage-blobs.md`. Update Rules and limits, Listing, Queryable Dimensions, Expiration and retention, and the EF read and commit sections.
- **FILE-019**. `CHANGELOG.md`. Add the Blob Storage key contract and the qualified EF fixes under `## [Unreleased]`.
- **FILE-020**. `src/Application.Storage/Documents/DocumentKey.cs`, `DocumentFilterQuery.cs`, and `src/Application.Storage/StorageFilterQuery.cs`. Document the key rule in `docs/features-storage-documents.md`.

## 6. Testing

- **TEST-001**. In FILE-012 verify constructor and initializer normalization, `BlobKey with`, case, outer Unicode whitespace, preserved inner spaces and separators, and null. Check invariant casing under `tr-TR`. Assert whitespace-only key parts and query containers become empty and validation fails. Test the full-scan policy for an empty normalized prefix. Assert equal keys have equal hash codes and one `HashSet<BlobKey>` entry. Resume a native or FilterModel token through an equivalent spelling. Test normalized FilterModel string and JSON operands with `Equal`, `NotEqual`, and `StartsWith` where supported.
- **TEST-002**. In FILE-013 upload `Reports/Q1.PDF`, read and check exists through lower and mixed padded spellings, overwrite, verify content and canonical readback, and delete by an equivalent spelling. Assert one listing entry. Upload into `Data` and `data` and assert one canonical catalog entry. Test `DeleteByPrefixAsync(" REPORTS ", "TMP/")` against `tmp/x` and an unrelated survivor. Exercise alias inputs in batch reads and same-client moves.
- **TEST-003**. In FILE-014 assert the EF table contains one row for alias writes, with both hashes computed from the canonical identifiers. Verify the second write replaces, `FailIfExists` conflicts, and the first ETag fails against the replacement. Confirm the persisted key and readback on all three relational engines.
- **TEST-004**. In FILE-012 retain tests for duplicate case-insensitive dimension names and add lookup and predicate casing coverage if absent. In FILE-015 write a dimension under mixed-case container text and query through different container and dimension spellings via native and FilterModel listing. Assert the dictionary uses one scope and one name identity. Verify case-sensitive string values remain distinct and in-memory still rejects explicit dimension operations.
- **TEST-005**. At minimum review three existing tests. In `DeleteByPrefixAsync_CaseDistinctContainers_DeletesOnlyRequestedContainer`, use a genuinely distinct neighboring container and query the intended one through an alias. In `ListPageAsync_CollationTies_ReturnsEveryKeyOnce`, replace `key/A` and `key/a` with canonically distinct names, use a proven equality pair for SQL Server, and preserve the unfiltered, prefix, dimension, and token assertions. In `ListContainersAsync_WithMixedCaseAndPunctuation_ReturnsOrdinalOrder`, verify canonical ordinal order `["_x", "a", "b"]` with a case variant of an existing entry. Audit all other key literals and data-driven fixtures. Record every changed test and preserved intent.
- **TEST-006**. In FILE-015 page at `Take = 1` through groups larger than the probe and compare exact order, count, and final token against the database tuple order. Include a group that straddles the lookahead, a deep anchor inside a group, punctuation and Unicode controls, and prefix and dimension filters. Use a database equality assertion for the SQL Server pair. On PostgreSQL deterministic and SQLite BINARY fixtures, verify that the same strings sort as distinct. Test extra collations explicitly before qualifying their fast path. Capture SQL for a common-case page and verify the plan has the claimed index access and sort behavior.
- **TEST-007**. In `SweepExpiredAsync_BlockedOldestCandidate_AdvancesAndDefers` run batch sizes 1 and 3 against an oldest candidate that always fails the interceptor. Assert one attempt, one skip, progress on younger candidates, and no pending mutation for the skipped entity in a later save. Release the failure, sweep once to delete the oldest, and verify another sweep is empty. Cover lease contention and concurrency or transient failure on SQL Server and PostgreSQL.
- **TEST-008**. Add `SweepExpiredAsync_ConcurrentSweepers_FinishWithoutReadDeadlock`. Use independent scopes, 12 rows, batches of five, and a shared start gate. Assert both results succeed, no candidate read fails with 1205, and the union of deleted keys is unique. A follow-up sweep confirms no due rows remain. Record ten consecutive post-change runs and the baseline count. Test a committed version or expiry change between discovery and acquire, and prove caller-owned isolation stays intact.
- **TEST-009**. In FILE-015 test lost acknowledgement for plain `UpdatePropertiesAsync`, new create-only upload, matching-ETag overwrite, expired-row create-only replacement, an `UploadManyAsync` item, and deletion. For update and upload cases require exactly one mutation transaction attempt, an indeterminate error with no conflict, and a fresh context that observes the new version, bytes, or properties. Compare a batch's failed item and successful sibling independently. For idempotent delete verify the retry path, one physical delete, and a missing key. An explicit conditional delete against a replacement still checks ETag.
- **TEST-010**. Add `DownloadAsync_ConcurrentInlineOverwrite_KeepsContentHashAndBytesTogether`. Seed a 1,024-byte blob and alternate two different payloads with verified SHA-256. Start one writer and 16 independent point readers together. Drain and dispose each result and compare length, SHA-256, and the recorded version where available. Run 60 seconds for each RCSI setting. Require all workers to make progress and report completed attempts, failures, and mismatches separately. Retain the existing ambient-transaction and multi-chunk regressions.
- **TEST-011**. Use the existing Document Storage unit and provider tests to verify aliases for partition and row keys. Check constructor and initializer equality, native and FilterModel query hashing, one versioned document through aliases, create-only conflicts, and deletion through an equivalent spelling.

Run the following checks from the repository root. Allow each command to finish before starting the next.

- **CHECK-001**. `dotnet build bITdevKit.slnx --nologo`.
- **CHECK-002**. `dotnet test tests/Application.UnitTests/Application.UnitTests.csproj --filter 'FullyQualifiedName~Storage.Blob|FullyQualifiedName~Storage.InMemoryBlob' --nologo`.
- **CHECK-003**. `dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter 'FullyQualifiedName~EntityFrameworkSqlServerBlobStoreProviderContractTests|FullyQualifiedName~EntityFrameworkPostgresBlobStoreProviderContractTests|FullyQualifiedName~EntityFrameworkSqliteBlobStoreProviderContractTests|FullyQualifiedName~EntityFrameworkBlobReliabilityTests' --nologo`.
- **CHECK-004**. Run `dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build --filter 'FullyQualifiedName~SweepExpiredAsync_ConcurrentSweepers_FinishWithoutReadDeadlock' --nologo` ten times sequentially. Record every exit status and sweep assertion. Set `BDK_BLOB_INLINE_STRESS=1` and run the same project filtered by TEST-010's method name. Clear the opt-in for normal runs.
- **CHECK-005**. Run the focused provider contract and dimension unit cases in `Infrastructure.UnitTests`, the Azure blob contract and Azurite contract in `Infrastructure.IntegrationTests`, and the Blob endpoint cases affected by normalization in `Presentation.UnitTests`. Report each suite that ran and any fixture that skipped.
- **CHECK-006**. Search with `rg -n 'new BlobKey|new BlobQuery|BlobFilterScope|ComputeSha256|\.StartsWith\(' src tests examples benchmarks`. Include target-typed construction, object initializers, and record copies in the source audit. Trace each raw input through `BlobKey`, `BlobQuery`, or the prepared blob filter scope and criteria before a blob hash or comparison. Check docs and XML examples for case-sensitive assumptions. Record job, CLI, HTTP, dashboard, MCP, retention, file helper, and standalone provider findings.
- **CHECK-007**. Run `git diff --check cec00f4ed..HEAD`. Verify commit scope and XML examples, the two requested documentation files, and the evidence reported for all qualification paths.

## 7. Risks & Assumptions

- **RISK-001**. A string-based entry point can bypass shared key normalization. Verify that FilterModel, prefix deletion, and file helpers use canonical values before hashing, lookup, and persistence.
- **RISK-002**. Normalizing case and outer whitespace does not make linguistic collation equalities identical to ordinal equality. ASCII detection alone is insufficient for arbitrary collations. Fall back to tuple ordering whenever a probe can miss members of a tie group or the optimizer fails the cost gate.
- **RISK-003**. An optimized query may need a second read and can observe concurrent changes between statements. The listing contract is a live traversal. Verify deterministic order and completeness against a fixed data set and preserve the existing documented concurrent behavior.
- **RISK-004**. A SQL Server discovery read may observe uncommitted state. Keep the isolation change at discovery and verify the mutation against committed expiry and concurrency state. A deadlock stress run count does not establish impossibility.
- **RISK-005**. The current ordinary SQL Server point read already uses stable-owner protection. A clean stress run qualifies the tested point-read paths and settings. The compiled batch read is a separate call site and must not be reported as covered by TEST-010.
- **ASSUMPTION-001**. The baseline's in-memory provider deliberately lacks Dimensions. Prove case-insensitive names and normalized scopes on the relational providers and keep the in-memory rejection coverage.
- **ASSUMPTION-002**. Blob and document keys use separate shared models with the same normalization rule. Provider identity encodings take those models as input.

## 8. Related Specifications / Further Reading

- [Blob Storage guide](../docs/features-storage-blobs.md)
- [Prior blob defects plan](pln-refactor-blob-storage-defects-1.md)
- [Dimensions specification](../docs/specs/spec-storage-dimensions.md)
- [ADR-0031: Single-query EF blob reads](../docs/adr/0031-single-query-ef-blob-read-for-small-blobs.md)
- [ADR-0044: Feature-owned Dimensions](../docs/adr/0044-independent-storage-dimensions.md)
- [ADR-0045: Bounded blob upload batches](../docs/adr/0045-bounded-attempt-all-blob-upload-batches.md)
- [Storage Dimensions benchmark fixtures](../benchmarks/Application.Benchmarks/STORAGE-DIMENSIONS.md)
- [SQLite collation and comparison rules](https://www.sqlite.org/datatype3.html#collating_sequences)
