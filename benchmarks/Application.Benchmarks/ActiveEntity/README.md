# ActiveEntity qualification

The Release BenchmarkDotNet runner compares generated ActiveEntity calls, direct provider calls, and native reads and writes. The EF Core repository benchmark compares a named projection and its total with the equivalent generic repository selection.

## Run the workloads

```bash
BDK_ACTIVEENTITY_SMOKE=1 dotnet run -c Release --project benchmarks/Application.Benchmarks -- \
  --filter '*ActiveEntity*' --job Dry --inProcess --artifacts /tmp/activeentity-smoke
```

The smoke profile uses one fixture size and a small set of read and write operations. The default profile includes both 10,000 and 100,000 rows for reads, four evenly populated statuses, 25-row pages, deep offsets, fresh and reused scopes, generated-key inserts, detached and tracked writes, both upsert paths, set mutations of 100 rows, and transactions of ten writes. The source generator cases use 1, 100, and 500 annotated models. Use the runner's filter to select a workload family.

Read setup checks the matched key, ordered page values, and total across the native, direct-provider, and public API paths. The read and write families also time the public API with operation logging enabled. The sink formats messages in memory and the checks verify that the operation was logged.

```bash
BDK_ACTIVEENTITY_ENGINE=SQLite dotnet run -c Release --project benchmarks/Application.Benchmarks -- \
  --filter '*ActiveEntityReadBenchmarks*' --job Short --artifacts /tmp/activeentity-sqlite-reads
```

`BDK_ACTIVEENTITY_ENGINE` accepts `SQLite`, `SQL Server`, `PostgreSQL`, or `LiteDB`. The LiteDB ownership benchmark always creates its own disposable files. SQL Server and PostgreSQL use the same Testcontainers image tags as the integration suite. SQLite and LiteDB use temporary files. Write verification and reset run outside the timed iteration.

Set `BDK_ACTIVEENTITY_ROWS=100000` and `BDK_ACTIVEENTITY_READ=DeepProjectionPage` to select the scaling case with an offset of 20,000. The smoke profile also limits reads to a reused scope. Set `BDK_ACTIVEENTITY_WRITE=SetUpdate` to isolate the 100-row set update.

Use the direct native benchmark as the within-engine baseline. Native EF writes use ordinary change tracking and save timing. ActiveEntity additionally validates write intent, checks visibility, and captures state for failure recovery. The separate save-boundary benchmark compares one save per write with one final save. The latter requires a caller that can defer persistence. The direct LiteDB engine benchmark uses a separate file with equivalent seed rows.

```bash
dotnet run -c Release --project benchmarks/Application.Benchmarks -- --activeentity-owner-diagnostics
```

The LiteDB diagnostic warms each scenario for 24 batches and samples 256 batches. It checks one indexed native lookup per request and measures the time from the scoped request to the start of the command, including owner admission and executor dispatch. Throughput includes scope setup and disposal. Each owner has 10,000 rows. The ActiveEntity benchmark store caps fallback materialization at 10,000 rows.

```bash
dotnet run -c Release --project benchmarks/Application.Benchmarks -- \
  --filter '*ActiveEntityLiteDbFallbackBenchmarks*' '*ActiveEntityLiteDbNumericKeyBenchmarks*' \
  --job Dry --inProcess --artifacts /tmp/activeentity-litedb-specialized
```

The LiteDB fallback cases compare compound ordering and distinct selection against equivalent client operations on the same native owner. The 10,000-row fixture contains tied timestamps, and setup verifies the total and the ordered page. The numeric-key cases compare native Int32 allocation with direct and public ActiveEntity inserts using a generated typed ID. Cleanup checks the returned key against the stored BSON before removing the row.

## SQL Server bulk insert

Compare the injected native inserter, the ActiveEntity bulk entry point, and ordinary ActiveEntity batch insertion on 1,000 and 10,000 identical maintenance-ticket rows. Each measurement includes one commit. The ordinary path clears tracked entries between groups of 100 to bound tracker growth. The benchmark verifies committed typed IDs in a separate context and resets the table outside measurement.

```bash
dotnet run -c Release --project benchmarks/Application.Benchmarks/Application.Benchmarks.csproj -- \
  --filter '*ActiveEntityBulkInsertBenchmarks*' --job Dry --inProcess --artifacts /tmp/bdk-activeentity-bulk
```

## Qualification evidence

BenchmarkDotNet writes the raw log and per-class CSV reports below the selected artifact directory. Store local qualification reports in `measurements/`, which Git ignores. Retain the command line, package lock, image digests, and host data with reports when comparing revisions.

The December 6–7 qualification run completed 55 Release Dry smoke cases across the four persistent backends. Separate Dry runs completed 12 EF primitive-key cases, nine generator cases, and three SQLite cases for a 25-row projection at offset 20,000 over 100,000 rows. The final review added six SQLite Dry cases for key lookup and a 100-row set update. Dry jobs demonstrate that the workload executes and verifies its results.

After the follow-up fixes, all 82 Release Dry smoke cases passed. The SQLite scaling run completed 16 additional Dry cases for 25-row entity and projection pages at offset 20,000 on 100,000 rows. The scaling cases verified values and order in both fresh and reused scopes. To repeat the scaling run, select `ActiveEntityReadBenchmarks`, set `BDK_ACTIVEENTITY_ROWS=100000`, and run separately with `BDK_ACTIVEENTITY_READ=DeepEntityPage` and `BDK_ACTIVEENTITY_READ=DeepProjectionPage`.

The full SQLite write profile passed 36 Dry cases, including all nine operations through the logging behavior. The generator profile passed nine cases at 1, 100, and 500 models.

Run the matched projection with identical fixtures in the baseline and candidate checkouts. Use `a139c8b2b` as the baseline and the readiness changes as the candidate. Bring the benchmark project references, `ActiveEntityRepositoryBenchmarks.cs`, `ActiveEntityBenchmarkStore.cs`, and `MaintenanceTicket.cs` into the baseline checkout. Leave its referenced DevKit sources at the baseline revision. Each trial uses 10,000 rows, 25 projected values, and a fresh context. Setup seeds distinct subjects and compares the unpaged totals and the ordered page values. Repeat with `SQL Server` and `PostgreSQL` as the engine value.

```bash
BDK_ACTIVEENTITY_ENGINE=SQLite dotnet run -c Release --project benchmarks/Application.Benchmarks -- \
  --filter '*ActiveEntityRepositoryBenchmarks*' --job Short --inProcess \
  --iterationTime 120 --warmupCount 3 --iterationCount 5 --artifacts /tmp/activeentity-repository
```

With distinct subjects, each engine completed two baseline and two candidate trials. The candidate generated projection's median was 2.193 and 2.232 ms on SQLite, 3.689 and 3.670 ms on SQL Server, and 2.672 and 2.582 ms on PostgreSQL. Across the six matched comparisons, its largest median-time increase was 1.41% and its largest allocation increase was 2.43%. Both were within the 15% investigation threshold. It allocated 7.2% to 11.2% more than the candidate repository controls. The generated path constructs query branches and a result containing the page and total.

The local run wrote its per-trial logs and CSV reports to `/tmp/bdk-ae-finish-results.4lMs5f`. Each trial directory identifies its engine, revision, and repetition. The logs include medians, and the CSV reports include means, standard deviations, allocations, and GC counts.

The generator emitted 2, 200, and 1,000 sources for 1, 100, and 500 models, containing 6,586, 664,540, and 3,351,740 characters. Roslyn reported cached ActiveEntity output for an unchanged rerun and modified output after an unrelated edit. This tracks the compilation-level ActiveEntity callback. The typed-ID generator uses the non-incremental driver interface.

In the focused EF tracking regression, a scalar update issued one visibility query and one update. It ran one full change-detection pass with both zero and 1,000 unrelated tracked rows. The pre-review provider ran three passes in both cases. The shared contracts also verify parameterized key lookups and scalar SQL projection. [EF Core regression tests](../../../tests/Infrastructure.UnitTests/EntityFramework/ActiveEntity/ActiveEntityPersistenceRegressionTests.cs) · [Shared provider contract](../../../tests/Infrastructure.IntegrationTests/ActiveEntity/ActiveEntityProviderContractTests.cs)

The recorded LiteDB diagnostic sampled 256 sequential requests and 1,024 requests in each four-scope scenario. Median admission was 5.10 µs for one scope, 131.85 µs for four scopes sharing an owner, and 14.70 µs for four independent owners. The one-call lookup ran in all three scenarios.

The comparison host was Linux x64 on an Intel Core i5-7600K with four logical cores, Btrfs, SDK 10.0.404, runtime 10.0.15, and BenchmarkDotNet 0.15.8. EF Core resolved to 10.0.15, SQLite reported 3.53.3, SQL Server 16.00.4325, PostgreSQL 16.16, and LiteDB used 6.0.0-prerelease.355. SQLite pooling was disabled for the temporary files. SQL Server and PostgreSQL used the default pooled clients with isolated containers.

- SQL Server 2022 image digest `sha256:4525e3efac9f3e241cb003bb2ff2a82818b502f37e12049d788b1a9fa7e13b7f`
- PostgreSQL 16 Alpine image digest `sha256:f2f98726820d0342055351c6e9d36e705f5bfffb3dd53ff556325114b08afb6d`

SQL Server, PostgreSQL, and SQLite passed their applicable integration and smoke lanes. The repeated comparisons cover the matched repository projection on those three engines. LiteDB passed the correctness, recovery, and smoke lanes. The DevKit readiness decision accepts the tested LiteDB prerelease. Deployments that require upstream production support still need an eligible v6 package. [Readiness decision](../../../docs/specs/spec-activeentity-production-readiness.md#release-qualification) · [Upstream v6 release checklist](https://github.com/litedb-org/LiteDB/issues/2623)

The [maintenance walkthrough](../../../docs/features-domain-activeentity.md#appendix-d-maintain-a-ticket-with-activeentity) uses the same generated model and EF mapping.
