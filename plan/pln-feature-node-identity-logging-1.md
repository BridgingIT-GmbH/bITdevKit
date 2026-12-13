---
goal: 'Correlate Serilog events with the canonical Metrics and Profiling node and process run'
version: '1.0'
date_created: '2026-12-12'
last_updated: '2026-12-12'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: ['logging', 'serilog', 'node-identity']
---

# Node identity in Serilog

This is the separately authorized follow-on to the completed [node-specific metrics plan](pln-feature-node-specific-metrics-1.md). Metrics completion and its accepted latency variance are frozen in `artifacts/metrics-storage/node-specific/metrics-completion-summary.json`. Logging implementation starts after that record and the metrics regression checks completed.

Use the existing shared `INodeIdentityProvider` and normalization. Add structured `NodeId` and `RunId` properties without resolving services or allocating properties per event. `RunId` distinguishes concurrent processes and restarts on one logical node and uses the same lowercase 32-digit representation as metric tags and Profiling run keys. Keep `MachineName` as a physical-host diagnostic. Existing persisted property bags need no schema change or combined dashboard.

- [x] Add a cached DevKit enricher and integrate the existing configuration, custom-action, web, and generic-host logging paths.
- [x] Resolve the final provider after all service registrations, preserve explicit identity injection and fluent overrides, upgrade bootstrap loggers, and define pre-DI and application-owned logger behavior.
- [x] Verify custom and normalized default identity against Metrics/Profiling, registration order, collisions, cached hot-path values, bootstrap initialization, duplicate setup, and normal host composition.
- [x] Update logging, identity, and sample guidance with public XML examples and fictional documentation samples.
- [x] Run focused logging/identity checks, normal root build, complete affected Presentation tests, structural/documentation audits, and diff checks sequentially. Preserve metrics proof artifacts without unrelated scale reruns.

Evidence belongs in `artifacts/metrics-storage/node-specific/logging/`. No commits, pushes, PR edits, user-host restarts, or user-database resets are part of this follow-on.


Validation completed on 2026-12-12:

- The normal root `dotnet build --nologo` passes with zero warnings and errors.
- All 11 focused logging cases pass. The tests compare real metric tags and a completed Profiling record, exercise both DevKit starters and standard host APIs, and verify bootstrap, collisions, identity injection, caching, and runtime log levels.
- The focused Common identity and metric-service filter passes 26 tests.
- The complete Presentation unit project passes 2,391 tests with no skips or failures.
- Structural/public XML, documentation-link, and `git diff --check` audits pass. The metrics EF schema remains exactly two entities and sets.

Actual commands, initial compile fixes, TRX files, current working-tree SHA, and final build evidence are recorded in `artifacts/metrics-storage/node-specific/logging/verification-summary.json`. The original metrics completion record retains its separate source and binary provenance. Normal builds update the UTC-based assembly revision, so final build hashes are recorded separately from the performance-run hashes. Logging changes do not alter metrics storage or native sampling; those scale runs were not repeated.

Bootstrap events remain explicitly unattributed before DI unless the application supplies the same provider instance. An application-owned final logger must add `Enrich.WithNodeIdentity(...)` itself. This follow-on adds correlation properties and sample output, without a new combined dashboard or log schema.
