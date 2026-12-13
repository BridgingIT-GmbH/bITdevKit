# ADR-0051 · Bounded metrics history windows

**Status** Accepted

**Date** 2026-12-13

**Deciders** bITdevKit maintainers

## Context

A seven-day chart of a one-second signal spans 604,800 observations per process. Reading all of them for each refresh would tie query cost to sampling frequency. Taking the latest 900 would hide most of the incident. A mean could erase a one-second spike entirely.

Operators also need to follow that spike into another dashboard. A relative interval changes while the operator moves between tools. A machine name alone can match several process runs.

## Decision

Keep the raw series and publish derived 60-second and 900-second summaries in the existing metrics provider. The background writer projects acknowledged observations into bounded, UTC-aligned buckets. Each field retains its first, lowest, highest and last observations with their original timestamps. A summary expires with the earliest contributing observation. Generation, owner, run and resource fencing still apply.

The reader divides a requested interval into aligned interiors and finer edges. It uses exact stream seeks, bounded fallback and a single request budget. It reports incomplete coverage when it cannot reconstruct a window. An operator can select a narrower range to query raw detail.

Use an inclusive start and exclusive end in UTC with millisecond precision. Investigation links pin both bounds and carry the selected logical node and optional run. Shared resources keep their own identity. Log identity filtering requires a separate, optional SQL Server upgrade.

## Alternatives considered

| Option | Benefit | Cost |
| --- | --- | --- |
| Read every retained observation | Exact values at any zoom | A week exceeds the default row and byte budgets |
| Aggregate each dashboard query in the database | Reduces response size | Requires provider-specific aggregation over stored payloads and repeated work on refresh |
| Store only minute means | Small records | Loses spikes, extrema timestamps and raw detail |

## Consequences

The foreground recorder keeps its existing API. Each continuously sampled stream can add 1,536 records a day. Sparse signals can cost more to summarize than to record. The queue favors raw observations under pressure. A restart can interrupt open buckets. Missing, expired or unsupported summaries can leave gaps, particularly for data recorded before deployment. No backfill runs at startup.

Deploy readers and writers together when consistent long-range coverage matters. Older readers continue using raw stream keys. Rolling back leaves derived rows to expire under normal retention. Monitor summary omissions and partial results when tuning capacity.

See [durable metrics](0049-durable-metrics-storage.md), [node ownership](0050-node-specific-metrics.md) and the [storage contract](../specs/spec-common-metrics-storage.md).
