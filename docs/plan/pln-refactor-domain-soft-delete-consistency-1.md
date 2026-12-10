---
goal: Unify audited and marker-only soft deletion across repositories and ActiveEntity
version: 8
date_created: 2026-12-09
last_updated: 2026-12-10
owner: bITdevKit
status: Completed
tags: [refactor, domain, repositories, activeentity, auditing, persistence]
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-green)

Make either `IAuditable` or `ISoftDeletable` sufficient for soft deletion when the corresponding
behavior is registered. Remove the additional soft-delete interface and forwarding members from
the fictional audited domain model. Preserve auditing, optimistic concurrency, aggregate loading,
and the failure recovery introduced by the preceding hardening changes.

The original consistency implementation and verification are complete. The subsequent repository
lookup and recovery fixes in sections 10 and 11 was explicitly authorized after the compatibility defect was reported.
That follow-up supersedes the production-code freeze only for this defect; repository defaults
and deletion modes remain unchanged.

The repository implementation is the compatibility baseline. This work adds the missing
ActiveEntity capabilities and simplifies the model; it does not change repository defaults,
constructors, deletion outcomes, or registration requirements.

## 1. Requirements & Constraints

- **REQ-001**: An entity implementing only `IAuditable` supports repository and ActiveEntity soft deletion through its audit behavior with `SoftDeleteEnabled = true`. `AuditState.Deleted` is authoritative. No `Deleted` forwarding property, `SetDeleted` forwarding method, or additional marker is required.
- **REQ-002**: An entity implementing only `ISoftDeletable` supports repository and ActiveEntity soft deletion through a standalone soft-delete behavior. Its `Deleted` property is authoritative. Registering this behavior enables soft deletion by default; no audit state is required.
- **REQ-003**: The supported configurations are `RepositoryAuditStateBehavior` for audited repositories, `RepositorySoftDeleteBehavior` for marker-only repositories, `ActiveEntityAuditStateBehavior` for audited ActiveEntity models, and a new `ActiveEntitySoftDeleteBehavior` for marker-only ActiveEntity models.
- **REQ-004**: Preserve repository defaults and deletion outcomes exactly. `RepositoryAuditStateBehaviorOptions.SoftDeleteEnabled` remains `true` by default; its existing `false` opt-out continues to select physical deletion. `RepositorySoftDeleteBehavior` continues to soft-delete when registered. For the new audit-only ActiveEntity capability, make soft deletion an explicit audit-behavior opt-in and keep its effective default physical deletion. Do not force identical defaults across APIs at the expense of repository compatibility.
- **REQ-005**: Use one deletion policy per ActiveEntity operation. Shared registration assigns audit behavior to auditable entities and standalone soft-delete behavior to marker-only entities. Explicitly configuring both ActiveEntity deletion behaviors for one entity is a configuration error, regardless of registration order. Repository setup uses the matching single decorator and does not stack the two deletion decorators.
- **REQ-006**: The supported model shapes for this work use one interface or the other. Remove the dual-interface synchronization workstream and dedicated dual-interface fixtures. Do not require both interfaces or add secondary deletion flags to an audited model. Keep existing interface signatures and do not rewrite stored application data.
- **REQ-007**: Enabled soft deletion retains the row, owned children, references, creation metadata, and current audit history. When the selected visibility option excludes deleted rows, apply that predicate before paging, counting, projection, or ID selection. Preserve configured tenant and authorization query filters. Keep existing repository visibility options unchanged.
- **REQ-008**: Extend ActiveEntity restoration through an explicit update of a retained entity with its current concurrency version. `AuditState.SetUndeleted()` selects audit restoration; `ISoftDeletable.SetDeleted(false)` selects marker restoration. An untouched null flag, ordinary replacement, or upsert must not implicitly restore a deleted ActiveEntity. Preserve the existing repository restoration path; do not add repository write guards in this change. Administrative loading stays outside ordinary filtered reads.
- **REQ-009**: ActiveEntity entity-based deletion preserves the caller's concurrency version. A stale delete cannot reload the latest version and then delete it. Missing entities do not become inserted tombstones. Retain the existing repository concurrency implementation and its preceding hardening fixes.
- **REQ-010**: For the ActiveEntity implementation, validation failure, lifecycle veto, cancellation, save failure, and confirmed transaction rollback must not persist a partial deletion. Preserve the existing in-place audit snapshot recovery and provider transaction ownership. Verify marker recovery through native provider state restoration. Keep repository behavior and the preceding repository audit-recovery fixes unchanged.
- **REQ-011**: Keep the existing repository set-operation behavior unchanged, including the audited guards added by the preceding hardening. In ActiveEntity, retain audited set-update rejection and reject physical `DeleteSetAsync` while either soft-delete behavior is enabled. ActiveEntity marker-only set updates may remain provider-native, but must apply the active visibility predicate and reject direct assignment of deletion state. An explicit ActiveEntity soft-delete opt-out permits physical set deletion.
- **REQ-012**: Preserve the existing repository marker constructors and the `excludeDeleted` read-visibility argument. Passing `false` must not become a physical-delete switch. Do not introduce repository options or require existing applications to change their registration to retain the same deletion outcome.
- **REQ-013**: ActiveEntity models carrying either interface require an explicit deletion policy for deletion. If neither appropriate behavior nor an explicitly disabled policy is configured, return `InvalidOperationError` before mutation. Unmarked entities keep ordinary physical deletion. Direct provider deletion of a marked entity must also fail when no policy is available, rather than silently removing a formerly retained row.
- **REQ-014**: The purchase-order reference model uses `IAuditable` as its sole deletion-related interface and keeps `IConcurrency`. Enable audit soft deletion explicitly in both the repository and ActiveEntity variants. Neither variant implements `ISoftDeletable` or declares deletion forwarding members. These sample choices do not change either API's general defaults.
- **CON-001**: Preserve the existing `IAuditable` and `ISoftDeletable` member contracts. Do not make one inherit the other. Add no package references or infrastructure dependencies to Domain.
- **CON-002**: Keep existing repository constructors and obsolete decorator aliases callable. Keep provider CRUD signatures source-compatible. New policy contracts are additive.
- **CON-003**: Support all ActiveEntity providers: EF Core, DevKit in-memory, and LiteDB. Run the repository and ActiveEntity matrix against SQL Server, PostgreSQL, and SQLite. Also verify marker behavior with DevKit in-memory and LiteDB repositories.
- **CON-004**: Keep the domain guide, canonical model sources, generated ActiveEntity sources, EF configurations, and source-drift guards synchronized. Feature guides contain fictional models, no namespaces or using directives in snippets, and no references to test projects or runnable applications.
- **CON-005**: Run top-level .NET builds and tests sequentially. Preserve the current working changes and the preceding hardening fixes. Do not commit or publish as part of this plan.
- **CON-006**: This consistency change does not modify repository production code. Treat the current repository decorators and options as the compatibility baseline. Repository work in this plan is limited to characterization tests, model simplification, and documentation that preserves their existing contract.

### Verified repository compatibility baseline

The current [repository audit options](../../src/Domain/Repositories/Behaviors/RepositoryAuditStateBehaviorOptions.cs)
initialize `SoftDeleteEnabled` to `true`. The [audit behavior constructor](../../src/Domain/Repositories/Behaviors/RepositoryAuditStateBehavior.cs)
creates those default options when none are supplied. Its entity `DeleteAsync` marks
`AuditState` and upserts when the option is enabled; otherwise it forwards deletion to the inner
repository. Preserve all of these paths.

- Registering `RepositoryAuditStateBehavior` without options continues to soft-delete.
- Setting its existing `SoftDeleteEnabled = true` continues to soft-delete.
- Setting its existing `SoftDeleteEnabled = false` continues to forward deletion to the inner repository.
- Registering `RepositorySoftDeleteBehavior` continues to soft-delete through `ISoftDeletable`.
- The marker behavior's existing `excludeDeleted` argument controls visibility only. It must not become a deletion-mode switch.
- Implementing an interface alone does not register a repository behavior. Undecorated repositories retain their current provider behavior.

Add regression cases for the no-options audit constructor, explicit enabled/disabled audit
options, both existing marker constructors, and undecorated repositories. Verify deletion through
both the ID and entity overloads. Check whether the raw row is retained, whether its deletion
state changes, and whether the same behavior is visible through a fresh repository/context.

### Audited soft-delete opt-in

For the ActiveEntity variant of an audited purchase order, enable retention on the audit behavior:

```csharp
services.AddActiveEntity(configuration =>
{
    configuration.For<PurchaseOrder, PurchaseOrderId>()
        .AddAuditStateBehavior(options => options.EnableSoftDelete())
        .UseEntityFrameworkProvider<PurchasingDbContext>();
});
```

`PurchaseOrder` implements `IAuditable` without `ISoftDeletable`. Calling
`AddAuditStateBehavior()` without the option enables auditing and leaves physical deletion in
place. Calling `AddAuditStateBehavior(options => options.EnableSoftDelete())` enables auditing
and retains deleted rows through `AuditState.Deleted`.

The repository contract stays unchanged: registering `RepositoryAuditStateBehavior` already
enables soft deletion by default, and its existing `SoftDeleteEnabled = false` option selects
physical deletion. Registering `RepositorySoftDeleteBehavior` keeps its existing marker-based
soft deletion. Existing repository applications require no registration migration.

The implemented ActiveEntity audit default is `false`, and the shared builder no longer gates
retention on `d.IsSoftDeletable`. Explicit opt-in enables the new audit-only capability. The
repository audit default remains `true`; its enabled and disabled registrations keep their
existing deletion outcomes.

### Purchase-order model configuration

Use the corresponding purchase-order type in each persistence variant. The repository model
inherits `IAuditable` through `AuditableAggregateRoot<PurchaseOrderId>`; the ActiveEntity variant
implements `IAuditable` directly. Both keep `IConcurrency`. All deletion metadata lives in
`AuditState`, without a second marker, a `Deleted` forwarding property, or a `SetDeleted` method.

Make the repository variant's intended retention explicit while retaining its current behavior:

```csharp
IGenericRepository<PurchaseOrder> orders = new RepositoryAuditStateBehavior<PurchaseOrder>(
    loggerFactory,
    innerRepository,
    new RepositoryAuditStateBehaviorOptions { SoftDeleteEnabled = true },
    currentUserAccessor);
```

Enable the ActiveEntity variant with the `AddAuditStateBehavior(options => options.EnableSoftDelete())`
registration above. Do not register a standalone soft-delete behavior for either audited variant.
Verify that deletion retains the order and its owned lines, records audit metadata, and hides the
order from ordinary reads in both variants. Restore through `AuditState.SetUndeleted()` and the
normal update path. Keep the existing audit JSON storage shape and repository defaults.

### Selected policy transport

Resolve an immutable deletion policy from the behaviors of `ActiveEntityContext<TEntity, TId>`.
The policy identifies `AuditState`, `DeletedFlag`, explicit `HardDelete`, or `Unconfigured`, together
with the visibility option and audit actor where applicable. A behavior exposes this information
through a small Domain-owned policy-source interface.

Enter that policy for the lifetime of `ActiveEntityContextScope.UseAsync`. Use a disposable,
asynchronous-flow-local stack keyed by provider instance. Providers read the policy belonging to
their operation; they do not mutate a shared provider option or infer the configured operation from
the current value of an entity's deletion flag. Restore the previous frame on nested calls,
exceptions, and cancellation. This supports DI registration and explicitly constructed contexts
without changing every provider method signature or freezing another context's options into a
shared provider.

`Unconfigured` does not activate a deletion filter. It prevents deletion of a marked type until the
application configures its intended behavior. Native provider calls remain low-level operations;
normal applications use the repository decorators or ActiveEntity entry points.

## 2. Implementation Steps

### Implementation Phase 1

- **GOAL-001**: Add failing contract cases before changing behavior. This phase has no implementation dependency. TASK-001 and TASK-002 are independent. Completion requires each new failure to identify one missing configuration or persistence behavior.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-001 | Extend `tests/Shared/Domain/AuditStatePersistenceContractTests.cs` with an `IAuditable`-only fixture, an `ISoftDeletable`-only fixture, and an unmarked fixture. Parameterize repository and ActiveEntity paths with their preserved defaults: repository auditing defaults to soft deletion, while audit-only ActiveEntity soft deletion requires opt-in. Cover existing repository opt-outs, enabled ActiveEntity auditing soft deletion, standalone marker soft deletion, ID/entity overloads, and raw-row verification. Retain existing hardening cases and scope new write guarantees to ActiveEntity. | Yes | 2026-12-10 |
| TASK-002 | Extend `tests/Domain.UnitTests/ActiveEntity/ActiveEntityRegistrationTests.cs` and add `ActiveEntitySoftDeleteBehaviorTests.cs` plus `tests/Domain.UnitTests/Repositories/RepositorySoftDeleteBehaviorTests.cs`. Cover both registration APIs, explicit contexts, declaration order, default overrides, conflicting policies, disabled policies, and preservation of the old repository `excludeDeleted` argument. | Yes | 2026-12-10 |

### Implementation Phase 2

- **GOAL-002**: Define the policy and registration contract. Depends on Phase 1. Execute TASK-003 before TASK-004 and TASK-005; those two tasks are independent. TASK-006 follows both. Completion requires the Domain registration and scope tests to pass without provider-specific dependencies.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-003 | Add `src/Domain/ActiveEntity/ActiveEntityDeletionPolicy.cs`, `ActiveEntityDeletionScope.cs`, and `Behaviors/IActiveEntityDeletionPolicySource.cs`. Implement the immutable policy and provider-keyed disposable scope described in section 1. Resolve exactly one policy owner in `ActiveEntityContext.cs`; enter and restore its frame in `ActiveEntityContextScope.UseAsync`, including its early-return path without operation behaviors. Leave custom provider method signatures unchanged. | Yes | 2026-12-10 |
| TASK-004 | Make `ActiveEntityAuditStateBehavior<TEntity>` expose the audit policy. Set `SoftDeleteEnabled = false` only in `src/Domain/ActiveEntity/Behaviors/ActiveEntityAuditStateBehaviorOptions.cs` for explicit audited opt-in; do not edit the repository audit options or their default. Remove the `softDelete && d.IsSoftDeletable` restriction in the shared ActiveEntity builder and keep per-entity registration consistent. Preserve the descriptor's marker meaning. Update only ActiveEntity test helpers and samples where an explicit enabled option is needed, and add tests locking the different API defaults. | Yes | 2026-12-10 |
| TASK-005 | Add `src/Domain/ActiveEntity/Behaviors/ActiveEntitySoftDeleteBehaviorOptions.cs` with `SoftDeleteEnabled = true` and `ExcludeDeleted = true`. Add `Behaviors/ActiveEntitySoftDeleteBehavior.cs`, constrained to `IEntity` and `ISoftDeletable`, and shared and per-entity `AddSoftDeleteBehavior` registration extensions. Shared defaults apply to marker-only types. Reject conflicting policy owners before writes; do not introduce dual-interface precedence or synchronization machinery or change repository constructors. | Yes | 2026-12-10 |
| TASK-006 | Test scope isolation and migration behavior. A marked entity with an unconfigured deletion policy returns `InvalidOperationError` before deletion. An explicit disabled behavior permits physical deletion. Reusing the same provider in distinct or nested contexts must not change another context's policy. Preserve the current `BeforeWriteAsync` rollback boundary and after-commit error semantics. Add XML documentation and examples for every new public symbol. | Yes | 2026-12-10 |

### Implementation Phase 3

- **GOAL-003**: Apply the ActiveEntity policy to native providers and prove repository compatibility without changing repository implementation. Depends on Phase 2. TASK-007 through TASK-010 are independent after the Domain contract compiles. Completion requires the ActiveEntity policy cases and the repository compatibility baseline to pass for each applicable provider.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-007 | Update `src/Infrastructure.EntityFramework/ActiveEntity/EntityFrameworkActiveEntityProvider.cs`. Replace type-only decisions in `DeleteAsync`, `FilterDeleted`, and the `WriteAsync` restoration check with the effective operation policy. Audit mode filters the mapped owned `AuditState.Deleted` directly, including JSON ownership; marker mode filters the mapped `Deleted` property. Stamp retained rows, advance concurrency, and reject unspecified marked deletion before mutation. Keep predicates server-side, preserve query filters, and retain tracked and detached snapshot recovery. | Yes | 2026-12-10 |
| TASK-008 | Update `src/Domain/ActiveEntity/Provider/ActiveEntityInMemoryProvider.cs`. Replace marker-only `IsDeleted` and the delete branch with the same policy decisions. Apply them to all reads, set selection, writes, and explicit restoration. Stage mutations inside the existing session and cloning boundaries; restore input state on rejected operations and outer transaction rollback. | Yes | 2026-12-10 |
| TASK-009 | Update `src/Infrastructure.LiteDB/ActiveEntity/LiteDbActiveEntityProvider.cs`, `.Write.cs`, `LiteDbActiveEntityQuery.cs`, and `LiteDbActiveEntityMapping.cs`. Replace static `SupportsSoftDelete` as a policy decision. In audit mode, read and write the nested audit deletion member using the configured BSON member names and serializers; do not require a top-level `Deleted` member. Keep native predicates before paging/counting, session ownership, concurrency checks, and rollback intact. Add explicit restoration through update using the same rules as EF. | Yes | 2026-12-10 |
| TASK-010 | Add repository compatibility tests in `tests/Domain.UnitTests/Repositories/RepositoryAuditStateBehaviorTests.cs`, `RepositorySoftDeleteBehaviorTests.cs`, and the shared relational contract. Exercise the no-options audit constructor, explicit true/false audit options, both existing marker constructors, and undecorated repositories through ID/entity deletion and fresh-context row verification. Verify that simplifying an audited model to `IAuditable` alone does not change its repository deletion outcome. Do not modify `RepositoryAuditStateBehavior.cs`, `RepositoryAuditStateBehaviorOptions.cs`, or `RepositorySoftDeleteBehavior.cs` as part of this plan. | Yes | 2026-12-10 |

### Implementation Phase 4

- **GOAL-004**: Simplify and synchronize the documented model. Depends on Phase 3. Execute TASK-011, then TASK-012; TASK-013 follows both. Completion requires the model source guards and all model persistence cases to pass with no audit forwarding members.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-011 | Remove `ISoftDeletable`, the computed `Deleted` property, and forwarding `SetDeleted` method from `tests/Domain.UnitTests/Domain/Model/Purchasing/PurchaseOrder.cs`, `Purchasing/Supplier.cs`, `Catalog/CatalogItem.cs`, and `Inventory/Stock.cs`. Keep every root auditable and concurrent. For the purchase-order model, explicitly enable audit soft deletion in both repository and ActiveEntity registration without changing defaults. Change restoration arrangements to call `AuditState.SetUndeleted()` and relax any model assertion-helper constraints that require `ISoftDeletable`; save through the ordinary update pipeline. | Yes | 2026-12-10 |
| TASK-012 | Remove the obsolete `Ignore(entity => entity.Deleted)` calls from the four configurations under `tests/Infrastructure.IntegrationTests/EntityFramework/DomainModel/` and the corresponding standalone configuration in `tests/Infrastructure.UnitTests/EntityFramework/PurchaseOrderPersistenceTests.cs`. Update `synchronize-active-model.py` if its adaptation assumes the old marker; regenerate `Active/` and its manifest. Keep JSON ownership, typed IDs, children, references, and concurrency mappings unchanged. | Yes | 2026-12-10 |
| TASK-013 | Update the four domain feature guides and marker XML documentation. Explain the two interface-only choices and the intentional API defaults: repositories retain their current audited/marker deletion behavior; audit-only ActiveEntity soft deletion is enabled explicitly. Document the new ActiveEntity standalone marker behavior, its set-operation limits, and restoration. Do not describe a repository default change or require repository registration migration. Keep the guide model sources synchronized and preserve existing repository sample options. | Yes | 2026-12-10 |

### Implementation Phase 5

- **GOAL-005**: Verify the full contract and report reproducible results. Depends on Phase 4. Execute TASK-014 through TASK-017 sequentially. Completion requires every required case to pass without skips, the documentation build to pass, and all owned test resources to be disposed.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-014 | Run `dotnet test tests/Domain.UnitTests --nologo --no-restore`. Cover policy resolution, both registration APIs, scope isolation, audit snapshot recovery, marker behavior, and generated model declarations. | Yes | 2026-12-10 |
| TASK-015 | Run the focused Infrastructure unit suite for `AuditStatePersistenceTests`, `ActiveEntityRestoreTests`, `ActiveEntityPersistenceRegressionTests`, and `PurchaseOrderPersistenceTests`. Extend the SQLite-backed shared contract to the three fixture shapes and both audited deletion modes. Use current compiled references or rebuild dependencies first; do not run top-level .NET commands concurrently. | Yes | 2026-12-10 |
| TASK-016 | Run `dotnet test tests/Infrastructure.IntegrationTests --nologo --no-restore --filter FullyQualifiedName~EntityFramework.DomainModel` against the existing SQL Server/PostgreSQL container fixture and isolated SQLite databases. Also run the deletion, visibility, restoration, and rollback cases of `ActiveEntityProviderContractTests` for EF, DevKit in-memory, and LiteDB, plus marker-only repository cases for DevKit in-memory and LiteDB. Keep these provider tests independent of unrelated external-service fixtures where possible. Record per-provider outcomes and commands. | Yes | 2026-12-10 |
| TASK-017 | Run `python3 tests/Infrastructure.IntegrationTests/EntityFramework/DomainModel/synchronize-active-model.py --check`, the guide snippet/source drift checks, documentation synchronization followed by the strict MkDocs build, and `git diff --check`. Confirm owned containers, database files, connections, and sessions are disposed. Update this plan's completion fields only for work actually completed. | Yes | 2026-12-10 |

## 3. Alternatives

- **ALT-001**: Keep both interfaces and forwarding properties on every audited aggregate. Rejected because it leaves the API mismatch and repetitive domain-model code in place.
- **ALT-002**: Make `IAuditable` inherit `ISoftDeletable`. Rejected because an audited entity need not use soft deletion, and it would force existing implementers to add members.
- **ALT-003**: Infer deletion intent solely from an interface or an already-set flag. Rejected because it overrides disabled behaviors, cannot distinguish configured physical deletion, and does not provide a complete query policy.
- **ALT-004**: Fix only the EF delete branch. Rejected because registration, read filtering, restoration, in-memory, and LiteDB would still disagree.
- **ALT-005**: Set mutable policy options on a provider when constructing a context. Rejected because another context using the same provider could overwrite them. Use the bounded operation scope instead.
- **ALT-006**: Implement audited bulk deletion by loading and saving each matching entity inside `DeleteSetAsync`. Rejected for this change because it alters the operation's performance and atomicity. Keep explicit rejection and ordinary entity writes.

## 4. Dependencies

- **DEP-001**: The current audit hardening changes, including `AuditState.Copy/RestoreFrom`, the EF before-write callback boundary, set-operation rejection, and the shared audit persistence contract. Preserve their behavior.
- **DEP-002**: Existing EF Core ownership, JSON mappings, concurrency tokens, generic merge strategies, and SQL Server/PostgreSQL/SQLite packages.
- **DEP-003**: Existing ActiveEntity context, behavior registration, in-memory session, LiteDB mapper/session, and transaction abstractions. Reuse their ownership and disposal boundaries.
- **DEP-004**: Existing Testcontainers fixtures and Docker for SQL Server and PostgreSQL. SQLite, DevKit in-memory, and LiteDB coverage must also run without those server containers.

## 5. Files

- **FILE-001**: `src/Domain/Model/Markers/IAuditable.cs` and `ISoftDeletable.cs` retain their signatures and receive clarified documentation. The new options type is ActiveEntity-specific.
- **FILE-002**: `src/Domain/Repositories/Behaviors/RepositoryAuditStateBehavior.cs`, `RepositoryAuditStateBehaviorOptions.cs`, and `RepositorySoftDeleteBehavior.cs` are read-only compatibility references for this change; their production behavior and defaults must not change.
- **FILE-003**: New `src/Domain/ActiveEntity/ActiveEntityDeletionPolicy.cs`, `ActiveEntityDeletionScope.cs`, and `Behaviors/IActiveEntityDeletionPolicySource.cs` carry the selected policy.
- **FILE-004**: `src/Domain/ActiveEntity/ActiveEntityContext.cs`, `ActiveEntityContextScope.cs`, the audit behavior and its options, the new standalone soft-delete behavior and `ActiveEntitySoftDeleteBehaviorOptions.cs`, and both registration extension files apply it.
- **FILE-005**: `src/Infrastructure.EntityFramework/ActiveEntity/EntityFrameworkActiveEntityProvider.cs`, `src/Domain/ActiveEntity/Provider/ActiveEntityInMemoryProvider.cs`, and `src/Infrastructure.LiteDB/ActiveEntity/` consume it.
- **FILE-006**: `tests/Shared/Domain/AuditStatePersistenceContractTests.cs`, Domain behavior/registration tests, and existing infrastructure unit and integration fixtures verify the contract.
- **FILE-007**: Canonical model sources under `tests/Domain.UnitTests/Domain/Model/`, model mappings and generated variants under `tests/Infrastructure.IntegrationTests/EntityFramework/DomainModel/`, and the standalone purchase-order mapping stay synchronized.
- **FILE-008**: The four domain feature guides listed in TASK-013 describe the resulting APIs without references to test infrastructure.

## 6. Testing

- **TEST-001**: For each interface-only fixture and both persistence APIs, verify create, reload, edit, soft-delete, hidden reads, retained raw row, owned state where present, and explicit restoration. Run this matrix on SQL Server, PostgreSQL, and SQLite.
- **TEST-002**: Verify visible single lookups, find-all, specifications, paged reads, counts, existence, projections, and ID selection. Deleted rows must be excluded before page boundaries and totals are calculated. Keep independent tenant filters effective.
- **TEST-003**: For auditable fixtures, verify creator preservation, update actor, delete actor/date/reason, restoration metadata, JSON reload, and in-place audit restoration after a rejected operation. Compare stored timestamp baselines at each provider's persisted precision.
- **TEST-004**: Verify stale deletion and restoration by entity, missing IDs, repeated deletion, cancellation, validation failure followed by another save, lifecycle veto, and explicit transaction rollback for the ActiveEntity changes and the preceding audited-repository hardening. Do not redefine repository marker write semantics in this work.
- **TEST-005**: Lock the verified repository compatibility baseline through both deletion overloads: audit options still default to `SoftDeleteEnabled = true`; omitting options retains rows; explicit true/false options preserve their existing outcomes; marker constructors preserve soft deletion and visibility choices; undecorated repositories keep their current behavior. Separately verify audit-only ActiveEntity default physical deletion and explicit soft-delete opt-in through shared, per-entity, and explicit-context registration. Do not add a dual-interface fixture matrix.
- **TEST-006**: Verify explicit physical deletion, disabled auditing soft deletion, disabled standalone soft deletion, unconfigured marked ActiveEntity deletion, and unmarked physical deletion. Include a shared provider used by contexts with different policies to catch policy leakage.
- **TEST-007**: Preserve the existing repository set-operation tests and behavior. For ActiveEntity, verify audited set-update rejection, enabled-soft-delete set-deletion rejection for both behaviors, physical set deletion after an explicit opt-out, and marker-only set-update filtering. Cover both ActiveEntity specification forms.
- **TEST-008**: Run the interface-only cases on DevKit in-memory and LiteDB ActiveEntity providers and repository implementations. Verify BSON member-name mappings for audit deletion and ensure no top-level `Deleted` field is required in audit-only documents.
- **TEST-009**: Preserve all existing complete-model checks for the four audited aggregate roots, owned lines, typed aggregate references, value objects, creation metadata, concurrency, and source/documentation synchronization. Specifically verify the purchase-order model uses only `IAuditable` for deletion, with soft deletion enabled in both persistence variants: deletion retains its row and owned lines, records audit metadata, excludes it from ordinary reads, and permits explicit restoration. Run those checks against SQL Server, PostgreSQL, and SQLite.
- **TEST-010**: Verify shared and per-entity registration order, replacement of shared defaults, duplicate policy rejection, explicit contexts, nested policy restoration, and policy cleanup after exceptions and cancellation.

## 7. Risks & Assumptions

- **RISK-001**: Existing ActiveEntity marker-only applications currently receive implicit provider soft deletion. The new standalone behavior makes that configuration explicit. Reject an unconfigured marked delete and document the registration migration so the change cannot silently turn retained rows into physical deletes.
- **RISK-002**: Changing repository defaults would silently alter existing deletion outcomes. The repository option default and decorators are frozen for this change. Adjust the ActiveEntity audit-only default and remove its marker gate together, and add compatibility tests proving repository defaults, explicit opt-outs, and marker registrations behave as before. No repository registration migration is permitted.
- **RISK-003**: The current fictional model includes forwarding members and EF ignore calls that become invalid when the redundant interface is removed. Update those sources, generated variants, configurations, and documentation together without changing the existing audit JSON storage shape.
- **RISK-004**: Query filtering after materialization produces incorrect paging and counts. Keep EF and LiteDB filtering in their native query paths and verify each read family.
- **RISK-005**: Broad filter bypass during restoration could cross tenant boundaries. Retain existing configured query filters and bypass only the selected deletion predicate during an explicit restore update.
- **RISK-006**: A successful save followed by an after-commit notification failure is not a rollback. Preserve committed audit/deletion state in that outcome and preserve existing commit-outcome-unknown handling.
- **ASSUMPTION-001**: This work changes persistence capabilities and registration, not purchase-order business transitions or the choice of audited/concurrent aggregate roots.
- **ASSUMPTION-002**: The application author authorizes administrative loading and restoration. This change does not add a public include-deleted query switch or a purge API.

## 8. Related Specifications / Further Reading

- [Domain modeling hardening](../specs/spec-domain-modeling-hardening.md)
- [Domain model guide](../features-domain.md)
- [Domain repositories](../features-domain-repositories.md)
- [ActiveEntity](../features-domain-activeentity.md)
- [Earlier ActiveEntity correctness work](./pln-refactor-activeentity-correctness-1.md)
- [Clean/Onion Architecture](../adr/0001-clean-onion-architecture.md)

## 9. Implementation notes and verification

The original consistency implementation left repository production files, constructors, option
defaults, and package references unchanged.
The four reference roots and generated ActiveEntity variants use only `IAuditable` and
`IConcurrency`, with audit soft deletion enabled explicitly in both persistence variants.
The SQL Server and PostgreSQL ActiveEntity contract uses the existing model database fixture,
so these checks do not start unrelated messaging or storage services.

The original compatibility run exposed a `RepositorySoftDeleteBehavior(inner, false)` defect.
Its null visibility specification caused single-record lookup and both delete overloads to throw
`NullReferenceException` before mutation. The initial characterization tests preserved that
outcome under the original production-code freeze. The user subsequently authorized fixing
this defect, as recorded in section 10. The new ActiveEntity visibility option works in all five
providers.

Verification completed on 2026-12-10:

- `dotnet test tests/Domain.UnitTests --nologo --no-restore -p:BuildProjectReferences=false`: 1,068 passed, zero skipped. A preceding normal build/test rebuilt Domain and its dependencies.
- `dotnet test tests/Infrastructure.IntegrationTests --nologo --no-restore -p:BuildProjectReferences=false --filter 'FullyQualifiedName~EntityFramework.DomainModel|FullyQualifiedName~ActiveEntityProviderContractTests|FullyQualifiedName~LiteDbSoftDeleteCompatibilityTests'`: 474 passed, zero skipped. This includes 62 ActiveEntity cases per provider, 27 audit/marker cases per relational provider, 75 complete-model and synchronization cases, and eight LiteDB repository compatibility cases.
- `python3 tests/Infrastructure.IntegrationTests/EntityFramework/DomainModel/synchronize-active-model.py --check`: passed. Runtime source/snippet drift guards passed in the integration suite.
- Documentation synchronization and strict MkDocs build: passed. The domain guide's Mermaid diagram parsed successfully.
- `dotnet test tests/Infrastructure.UnitTests --nologo --no-restore -p:BuildProjectReferences=false --filter 'FullyQualifiedName~AuditStatePersistenceTests|FullyQualifiedName~ActiveEntityRestoreTests|FullyQualifiedName~ActiveEntityPersistenceRegressionTests|FullyQualifiedName~PurchaseOrderPersistenceTests'`: 73 passed, zero skipped.
- `git diff --check`: passed. No repository production or package-reference changes. Owned SQL Server/PostgreSQL containers, database connections, LiteDB sessions, and temporary database files were disposed.

The original consistency implementation passed 1,615 tests with zero failures or skips.

## 10. Authorized follow-up: include-deleted repository lookups

The user authorized repairing the repository defect after reviewing the completed consistency
work. Replace the null visibility specification with an always-true specification when
`excludeDeleted` is false. This fixes ID lookup, existence checks, ID-based and entity-based deletion,
and specification-based lookup without adding null handling to every repository read path.

The default constructor continues to hide deleted rows. The explicit false option includes them
while preserving caller criteria and provider query filters. Entity deletion still sets the marker
and upserts the row; it does not physically remove data. Audit behavior, bulk-operation semantics,
public signatures, EF mappings, stored data, and package references are unchanged. The obsolete
marker decorator alias inherits the fix through its existing base class.

The former exception-characterization branches are replaced with successful lookup and retained-row
assertions. New coverage exercises null, false, and true deletion flags through ID, specification,
list, projection, count, existence, and missing-record queries. Repository deletion is verified
through both overloads with visibility enabled and disabled, including fresh-context reads.

Before the fix, the updated focused unit suite reproduced five null-reference failures.
Follow-up verification completed on 2026-12-10:

- `dotnet test tests/Domain.UnitTests --nologo --no-restore`: 1,074 passed, zero skipped. This includes the in-memory repository regression cases and a rebuild of Domain and its dependencies.
- `dotnet test tests/Infrastructure.UnitTests --nologo --no-restore -p:BuildProjectReferences=false --filter 'FullyQualifiedName~AuditStatePersistenceTests|FullyQualifiedName~ActiveEntityRestoreTests|FullyQualifiedName~ActiveEntityPersistenceRegressionTests|FullyQualifiedName~PurchaseOrderPersistenceTests'`: 81 passed, zero skipped.
- `dotnet test tests/Infrastructure.IntegrationTests --nologo --no-restore -p:BuildProjectReferences=false --filter 'FullyQualifiedName~EntityFramework.DomainModel|FullyQualifiedName~LiteDbSoftDeleteCompatibilityTests'`: 194 passed, zero skipped. This includes 35 shared cases per relational provider, 75 complete-model and synchronization cases, and 14 reopened LiteDB compatibility cases.
- Documentation synchronization and strict MkDocs build: passed.
- ActiveEntity model source synchronization and `git diff --check`: passed. Test-owned database containers and files were disposed.

The follow-up ran 1,349 passing tests. It changes only `RepositorySoftDeleteBehavior.cs` in
repository production code, preserving audit behavior and all deletion-mode defaults.

## 11. Authorized follow-up: deletion concurrency, recovery, and missing rows

The user authorized fixing the three reproduced repository review findings and verifying the
fixes on all five persistence providers. This supersedes the earlier repository-code freeze
for these corrections while keeping audited retention defaults, marker visibility defaults,
constructor signatures, and physical-delete opt-outs unchanged.

Marker deletion stages a copy of the current stored entity, applies the submitted concurrency
version, and calls the existing-row update path. The original caller is acknowledged only after
that update succeeds. A rejected delete therefore cannot leave a marker in tracked or in-memory
state for a later unrelated write to save. EF Core merges the staged copy into an already tracked
root and restores tracked values, versions, and states if the write fails.

Audited deletion checks for an existing visible row, preserves creation metadata, and updates
that row with deletion and update audit fields. It no longer calls upsert. In-memory and LiteDB
updates also require an existing row, closing the insertion path if a row disappears between
lookup and update. Applications that intend insertion use `InsertAsync` or `UpsertAsync`.
The existing public LiteDB store upsert signature remains callable.

Regression coverage exercises stale callers, failed database saves followed by unrelated writes,
tracked and detached marker deletion, missing audited entities through both overloads, and native
missing-row updates. The common relational contract runs on SQL Server, PostgreSQL, and SQLite;
additional native repository tests cover LiteDB and in-memory storage.

Verification:

- Domain unit tests: 1,074 passed.
- Focused infrastructure unit tests: 87 passed, including SQLite recovery and aggregate persistence.
- Provider integration suite: 241 passed, zero skipped. This includes 41 relational contract cases per provider, 75 complete-model and synchronization cases, 16 native recovery cases, 14 marker compatibility cases, and 13 LiteDB repository contract cases.
- Model source synchronization and strict documentation build: passed.

The broader `Infrastructure.UnitTests` suite filtered to `EntityFramework` passed 837 tests,
including the focused cases above. All verification runs completed without skipped tests.
Test-owned database containers and temporary files were disposed; no package references or
central package versions were changed.
