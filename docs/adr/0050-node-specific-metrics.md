# ADR-0050: Node-Specific Metrics

**Status:** Accepted

**Date:** 2026-12-12

**Deciders:** bITdevKit maintainers

## Context

Applications retain metrics, usage measurements, and history in one configured provider. Several processes can use the same application database. Operators need to inspect one logical node across restarts, one process run, or all nodes.

Process activity and shared inventory have different owners. CPU and transferred bytes belong to a producing run. Stored document counts and physical database allocation belong to a resource, even when another node collects them. Treating every measurement as process-owned duplicates shared usage and hides resources from unrelated node views.

Profiling already captures process identity. Metrics and Profiling need one identity service without requiring either feature to enable the other.

## Decision

Use the feature-neutral `INodeIdentityProvider` and immutable `NodeRun`. A normalized machine name supplies the default logical `NodeId`; configuration can override it. A full GUID `RunId` changes on process restart. Concurrent runs can share a logical node. Profiling foreign keys, correlation, archives, and process control continue to identify the exact run.

Store ownership separately from collector provenance. Node/run observations contain their producer. Shared observations contain an opaque resource ID and the collector node/run. Every shared application resource appears once in every node/run view and in All nodes, independently of local feature configuration.

Use independent writer admission per run. Coordinate each shared resource through a renewable provider-backed token and increasing fence. The collector captures its authority before measurement. A delayed result cannot acquire a newer token. Existing background services perform periodic and on-demand work without a Jobs or Broadcasting dependency. Pending provider markers route on-demand requests to an eligible collector.

Keep exactly two annotated EF entities and sets for `__Metrics_Records` and `__Metrics_State`. Typed Global, RunWriter, and ResourceLease rows share the state table. Query headers remain indexed scalar columns; bounded JSON contains values and operational metadata. Native LiteDB retains its managed records/state collections.

Read every Metrics dashboard selection through bounded indexed provider queries and a short bounded cache, including the serving node. Never hydrate another run's counters into a new recording accumulator. Combine additive latest contributions once and duration sums/counts by weight. Keep non-additive gauges and history separate per run. Preserve one-second points, timestamps, gaps, and explicit partial or stale coverage.

Dashboard pause/resume uses Broadcasting against an active process target snapshot. Code controls remain local. Global commands never lift local disables or scopes. Overrides are transient and are not inherited by joining processes. Storage pause blocks all metrics-provider I/O; cached stale views and Broadcast resume remain available.

Clear always covers the entire application provider. Commit the durable generation fence before Broadcasting local resets. Reconciliation resets writers that missed the notification before they acknowledge the new generation. Preserve pause state. Keep active or referenced metadata and remove inactive metadata through bounded indexed retention work.

SQL Server and PostgreSQL support shared coordination and reads. SQLite retains metrics persistence with its engine write limits. Memory and native Direct-mode LiteDB coordinate their local stores only. No compatibility conversion or automatic live-database migration is provided.

This decision supersedes ADR-0049's single-writer restriction, cache-only dashboard reads, and restart hydration. Its asynchronous recording, two-store layout, retention, and generation fence remain accepted.

## Consequences

Node analysis survives restarts and load-balanced page requests. Shared usage avoids duplicate measurement and remains visible across selections. A crashed resource collector can be replaced after its lease expires.

Views lag collection by the flush, cache, and refresh intervals. Unflushed data can be lost on a crash, and bounded buffering can drop data during a long outage. Query budgets can return incomplete coverage; the UI must not present it as a complete total.

Global controls report delivery per target rather than atomic application-wide success. Shared coordination adds indexed state writes. Local providers cannot coordinate independent databases or unsafe shared native files.

## Alternatives considered

- Reuse a process GUID as the logical node. This loses the node's identity after restart.
- Import retained totals into the current accumulator. Concurrent runs would count old contributions again.
- Add node tags to shared inventory. This duplicates one resource across collectors and hides it in other node views.
- Let every node sample shared stores. This repeats catalog and sampling work and creates competing observations.
- Persist global pause policy. Ad hoc commands do not need joining-node synchronization or a consensus protocol.
- Add a metrics table for each owner or feature. Typed state rows and indexed headers fit the existing two-store contract.

## References

- [Durable metrics storage](0049-durable-metrics-storage.md)
- [Metrics](../features-metrics.md)
- [Metrics storage contract](../specs/spec-common-metrics-storage.md) and [health report ownership](../specs/spec-common-metrics-storage.md#health-reports)
- [Profiling](../features-profiling.md)
- [Storage usage](../features-storage-usage.md)
