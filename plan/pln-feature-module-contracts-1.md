---
goal: 'Implement Module Contracts, deferred Notifier publication, and the Modules dashboard'
version: '1.3'
date_created: '2026-12-16'
last_updated: '2026-12-16'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: [feature, modules, contracts, requester, notifier, entity-framework, dashboard, mcp]
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-green)

Implement the [Module Contracts specification](../docs/specs/spec-common-modules-contracts.md). WeatherFiesta's Core and Subscriptions modules communicate through their public contracts in their respective Application layers. The Modules dashboard shows the host's modules even when none expose contracts.

Deliver Module Contracts and deferred publication in one release. Each feature must work independently. Phases 1 and 2 cover contracts, phases 3 and 4 cover deferred publication, and phase 5 adds the dashboard. Phase 6 checks the framework in existing test hosts. [Phase 7](#implementation-phase-7) applies the same APIs to WeatherFiesta's existing subscription plans. Phase 8 updates developer and agent guidance and verifies the release.

## 1. Requirements & Constraints

- **REQ-001** In `IModule.Register`, call `AddModuleContracts` once with two markers in Contracts and Application order. Accept generic arguments, two `Type` arguments or a collection. Scan only those two assemblies. Do not infer ownership from names or load order.
- **REQ-002** Discover public Pull interfaces through `IModuleContract` and public Push types through `INotification`. Support multiple interfaces for one entity, custom operations, and providers that expose only notifications.
- **REQ-003** Preserve project-owned queries, cancellation, results, and configured Requester behaviors. Keep lookup conventions in documentation and examples.
- **REQ-004** Expose immutable per-host metadata for providers and direct consumers. Preserve unattributed consumers and contracts without subscribers. Support reciprocal module dependencies in either registration order.
- **REQ-005** Skip handlers belonging to disabled modules only when the subscriber scope behavior is configured. Keep normal DI for required, optional, and replaced services.
- **REQ-006** Keep `PublishAsync` immediate. Support `PublishAfterCommitAsync` for any Notifier notification. Reject scheduling outside a supported transaction. Dispatch only the successful attempt's notifications after commit, outside EF Core retry and rollback handling.
- **REQ-007** Deliver the read-only Modules page, a working example in WeatherFiesta, feature references, decision guides, and offline `bdk` MCP guidance in this release.
- **REQ-008** Extract WeatherFiesta's existing Free, Basic, Pro, and Enterprise plans into a second module, Subscriptions. Preserve authenticated API routes, authorization, responses, and plan behavior. Keep city follows (`UserCity`) in Core. Exclude payment processing and new pricing rules.
- **SEC-001** Apply the dashboard group's authorization to pages and fragments. Display registration metadata only. Never expose payloads, configuration values, or customer data in diagnostics or failure logs.
- **CON-001** Keep dependencies pointing inward. Use existing packages. Contracts assemblies reference no module internals or foreign Contracts projects. Only consuming Application projects reference foreign contracts. A composition root can reference its own provider markers.
- **CON-002** Preserve existing module selection, manual DI registrations, Notifier execution options, and hosts without EF Core, modules, or a dashboard. No new required host setup for existing callers.
- **CON-003** Exclude runtime tracing, transitive dependency analysis, module administration, query generation, automatic entity notifications, durable delivery, and transaction integrations beyond `DatabaseTransactionPipelineBehavior`.
- **GUD-001** Follow [repository guidance](../AGENTS.md). Use public top-level classes, XML documentation with examples for public APIs, structured logging, and the existing xUnit, Shouldly, and NSubstitute test conventions.

## 2. Implementation Steps

Paths are relative to the repository root. Section 5 defines directory abbreviations used in the task tables. Each phase declares prerequisites. Within a phase, follow task order unless a task explicitly permits independent work. Run builds and tests sequentially in a shared checkout. Mark a task complete and enter its date only after its checks pass.

### Implementation Phase 1

- **GOAL-001** Provide typed Pull contracts and Requester delegation without a dependency on module hosting.
- **Prerequisites** None.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-001 | In `src/Common.Abstractions/IModuleContract.cs`, add the empty marker in `BridgingIT.DevKit.Common`. In `CU/Contracts/ILookupContract.cs`, derive `ILookupContract<TId, TInfo>` from it. Copy the two method signatures from [Pull through Requester](../docs/specs/spec-common-modules-contracts.md#pull-through-requester). Document recommended results for missing, repeated, and empty IDs and unspecified ordering. | Yes | 2026-12-16 |
| TASK-002 | Add `CU/Contracts/LookupContractBase.cs`. Accept `IRequester`, `Func<TId, IRequest<TInfo>>`, and `Func<IReadOnlyCollection<TId>, IRequest<IReadOnlyList<TInfo>>>`. Expose protected `Requester`. Each method invokes its factory and calls `SendAsync` once with the caller token. Return the original result, including errors. Forward empty and duplicate input unchanged. | Yes | 2026-12-16 |
| TASK-003 | Add `CT/Utilities/Contracts/LookupContractTests.cs`. Exercise both operations with a non-Guid key, a custom marker-only interface, and a query result that deliberately preserves duplicates. Verify factory arguments, token, calls, and error identity. | Yes | 2026-12-16 |

**Exit** TEST-001 passes. Consumers can compile against the contract types without referencing `Common.Modules` or EF Core.

### Implementation Phase 2

- **GOAL-002** Discover public contracts, record direct consumers, and apply module enablement at the subscriber.
- **Prerequisites** Phase 1.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-004 | Add `CM/Contracts/ModuleContractInfo.cs`, `ModuleContractConsumerInfo.cs`, and `ModuleContractKind.cs` with the [specified fields](../docs/specs/spec-common-modules-contracts.md#contract-metadata). Extend `CM/IModuleRegistry.cs` with read-only `Contracts` and an empty default for existing implementations. Keep `Modules` and its lifecycle order unchanged. | Yes | 2026-12-16 |
| TASK-005 | Add `CM/Contracts/ModuleContractDiscovery.cs`. Enumerate public closed contract interfaces assignable to `IModuleContract` and concrete public closed notification classes assignable to `INotification`. Match each interface to one concrete closed implementation in the Application assembly by assignability. Ignore DTOs, unrelated types, abstract classes, and open generics. Do not scan other assemblies or register notification handlers. | Yes | 2026-12-16 |
| TASK-006 | Add generic and runtime marker overloads of `AddModuleContracts` to `CM/ModuleExtensions.cs`. Share validation and discovery across the overloads. Use the explicit owner or the module currently registering in the host registry. Restore the previous owner even on failure. Validate the entire discovery result before adding scoped descriptors. Repeated identical mappings are idempotent. Reject conflicting owners, conflicting mappings, and zero or multiple candidates with the module, contract, and candidate types or searched assembly. | Yes | 2026-12-16 |
| TASK-007 | In `CM/ModuleRegistry.cs`, retain the owner, discovered types, and exact descriptors added for each provider. Extend the failure cleanup in `CM/ModuleExtensions.cs` at `RegisterModule` so a later exception in `Register` removes only that attempt's entries and descriptors. Preserve existing module cleanup and allow a clean retry. | Yes | 2026-12-16 |
| TASK-008 | In `CM/ModuleBuilderContext.cs` at `EnsureRegistry`, arrange lazy metadata construction for the existing per-host registry. Read the completed service descriptors when the built host first requests `Contracts`. Resolve the configured singleton module accessors from that host. Avoid building a temporary container or resolving accessors while the registry singleton is being constructed. Cache a read-only snapshot per host. | Yes | 2026-12-16 |
| TASK-009 | In `CM/Contracts/ModuleContractConsumerDiscovery.cs`, inspect registered implementation types for direct constructor parameters matching discovered interfaces and registrations of closed `INotificationHandler<T>`. Include optional parameters. Use `IModuleContextAccessor.Find` for the consumer type. Keep unknown owners null. Deduplicate by contract, module, and concrete type. Preserve the provider when DI replaces a service. Never invoke factories, construct handlers, or follow indirect calls. | Yes | 2026-12-16 |
| TASK-010 | Add `CM/Requester/ModuleScopeNotificationHandlerBehavior.cs` independently of TASK-004 through TASK-009. Implement the existing `IPipelineBehavior<,>` pattern with `IsHandlerSpecific()` returning true. Resolve the handler's module, retain the module logging scope, and return a successful step without invoking a disabled handler. Call `next` for enabled or unknown handlers. Opt in through `NotifierBuilder.WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior<,>))`. | Yes | 2026-12-16 |
| TASK-011 | Add `PT/Web/Modules/ModuleContractRegistrationTests.cs`, `ModuleContractConsumerTests.cs`, and `ModuleScopeNotificationHandlerBehaviorTests.cs`. Reuse the host construction in `ModuleRegistrationTests.cs`. Define public contracts in `tests/Presentation.UnitTests.ModulesFixtures/ContractFixtures.cs` and valid implementations in `PT/Web/Modules/ContractFixtures.cs`. Select a different Application marker for missing and ambiguous candidates. Exercise the real Notifier pipeline and a host with neither EF registration nor a dashboard. | Yes | 2026-12-16 |

**Exit** TEST-002 and TEST-003 pass, including failure cleanup, reverse registration order, an optional parameter, a replaced service, and two independent hosts.

### Implementation Phase 3

- **GOAL-003** Add deferred publication to Notifier without referencing modules or a database provider.
- **Prerequisites** None. This phase can proceed independently of phases 1 and 2.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-012 | Add the [proposed generic signature](../docs/specs/spec-common-modules-contracts.md#deferred-publication) to `CU/Requester/Notifier.cs`. Give `INotifier` a default failed result for implementations without scheduling support. Ensure `NoOpNotifier.cs` and existing custom implementations never report a successful schedule without an active owner. Preserve both existing publication APIs. | Yes | 2026-12-16 |
| TASK-013 | Add `CU/Requester/DeferredNotificationContext.cs` and register it once per DI scope with `TryAddScoped` in `NotifierBuilder.cs`. Keep the current attempt local to the async execution flow. Use an opaque owner identity, a pending collection, and a disposable binding that restores the prior state. Support joining the same owner, suspending an unrelated owner, detaching a committed batch once, and discarding an uncommitted batch on disposal. Keep EF types out of this project. | Yes | 2026-12-16 |
| TASK-014 | Implement `Notifier.PublishAfterCommitAsync` in `CU/Requester/Notifier.cs`. Honor scheduling cancellation. Without an active supported owner return a failed `IResult` and never call `PublishAsync`. Otherwise capture the typed notification and publication options, following the copy conventions in `NotifierDetachedExecutor.Start`. Return scheduling success immediately. Do not wait for commit inside the request handler. | Yes | 2026-12-16 |
| TASK-015 | In `DeferredNotificationContext.cs`, drain a detached batch by calling the existing typed `PublishAsync` once per entry. Use `IHostApplicationLifetime.ApplicationStopping` or `CancellationToken.None`, following `NotifierDetachedExecutor.ExecuteAsync`. Preserve the chosen execution mode. Log each reported failure or exception with notification type, ID, and available request correlation. Continue with later entries unless the host is shutting down. | Yes | 2026-12-16 |
| TASK-016 | Add `CT/Utilities/Requester/DeferredNotificationTests.cs`. Exercise the Notifier builder, a custom `INotifier` implementing the old API, the fallback notifier, an ordinary non-module notification, discarded attempts, and separate concurrent flows. Verify that only successful scheduling adds work. | Yes | 2026-12-16 |

**Exit** TEST-004 passes without module registration, a DbContext, or a web host.

### Implementation Phase 4

- **GOAL-004** Tie each pending batch to the transaction that can commit it.
- **Prerequisites** Phase 3.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-017 | In `EF/Requester/DatabaseTransactionPipelineBehavior.cs`, inject the scoped context when available. Keep the existing constructor and delegate to a longer overload so direct callers and hosts without Notifier still work. In `Process`, create a fresh binding inside each execution strategy attempt after `BeginTransactionAsync`. Use the actual transaction as the owner identity. | Yes | 2026-12-16 |
| TASK-018 | In the existing `CurrentTransaction` branch, join only the matching active owner. For an externally owned transaction, run the request without a scheduling target. Restore the previous binding on exit. A nested request cannot commit, discard, or drain its parent's batch. Discard the attempt's pending work on failure, rollback, cancellation before a successful commit, and retries, regardless of `RollbackOnFailure`. | Yes | 2026-12-16 |
| TASK-019 | Return the request result and only the committed batch from `strategy.ExecuteAsync`. After the strategy, transaction disposal, and binding cleanup, await batch dispatch while the DI scope is alive. Never publish from the transaction's catch or retry block. Once commit succeeds, caller cancellation and publication failures must leave the committed result intact. | Yes | 2026-12-16 |
| TASK-020 | Add `IT/EntityFramework/Requester/DeferredNotificationTransactionTests.cs`. Use the existing EF Core SQLite package with an open in-memory connection, real Requester and Notifier pipelines, and an independent read context in the subscriber. Run without module registration. Force one transient failure before commit through a test execution strategy. Count committed writes, attempted publications, and retries separately. | Yes | 2026-12-16 |

**Exit** TEST-005 and TEST-006 pass. A subscriber can read the committed row, and a publication failure never replays the write.

### Implementation Phase 5

- **GOAL-005** Show general module information and both directions of each registered dependency without invoking application code.
- **Prerequisites** Phase 2. No dependency on deferred publication or EF Core.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-021 | Add `MD/DashboardPageProvider.cs` and `MD/DashboardEndpoints.cs` following `PW/Entities/Dashboard`. Use page key `modules`, title **Modules**, group `bdk`, group order 0, and navigation and card order 11 after **System**. The card links to Overview with total, enabled, and disabled counts. Omit navigation and card when the registry is absent or the key is disabled. | Yes | 2026-12-16 |
| TASK-022 | Map read-only GET routes `/modules`, `/modules/contracts`, and their respective `/content` fragments under the authorized dashboard group. Build URLs with `DashboardPath.Combine` and the configured group path. Declare `overview` and `contracts` in `DashboardPage.RememberedViews`. Keep access checks on direct visits and fragments. | Yes | 2026-12-16 |
| TASK-023 | Add `MD/ModulesDashboardHandlers.cs` and `MD/Pages/ModulesDashboardViewModel.cs`. Project the host registry in priority and name order. Use `ModuleRegistry.IsRegistered(Type)` for that host, never the instance's compatibility flag. Show enabled state and contract counts in the overview. Expand a module for registration status, priority, concrete type, assembly name and version. Keep unavailable registration information distinct from a negative result. Isolate contract read errors so general module details remain usable. | Yes | 2026-12-16 |
| TASK-024 | Derive both indexes in `ModulesDashboardHandlers.cs` from the same snapshot. Count distinct provided types and distinct consumed foreign types per module. Group consumers under each contract by module, then type. Show an implementation only for Pull. Keep disabled modules visible, unknown owners unlinked under **Unknown module**, and zero subscribers labeled **No known consumers**. Use full type identity to disambiguate equal short names. | Yes | 2026-12-16 |
| TASK-025 | Add `MD/Pages/Index.cshtml`, `ViewNavigation.cshtml`, `Overview.cshtml`, and `Contracts.cshtml`. Use the shared RazorSlice layout, routed tabs, and expandable rows. Link a selected module to a contract and back to each provider or known consumer. Use `module` for Overview selection and `contract` for the expanded contract. Map identifiers only to registry entries. Keep both reciprocal edges visible without cycle warnings. | Yes | 2026-12-16 |
| TASK-026 | In `MD/Pages/Contracts.cshtml` and `Script.cshtml`, add filters `provider`, `consumer`, `kind`, and case-insensitive name substring `q` with shared `FilterActions`. A matched contract retains its full consumer list. Use `Shortener` and accessible full names. Keep the toolbar and tab links outside `createRefresher` fragments. Preserve filters, focus, selection, and expanded rows. Render all matches without paging. Cover every [availability state](../docs/specs/spec-common-modules-contracts.md#availability-and-accessibility). | Yes | 2026-12-16 |
| TASK-027 | Embed the existing `docs/assets/features/modules.svg` in `PW/Presentation.Web.csproj`, map `modules` in `PW/Dashboard/DashboardFeatureIcons.cs`, and set the card feature key. Extend `PT/Web/Dashboard/DashboardFeatureIconTests.cs` and `DashboardPageFilteringTests.cs`. Add `PT/Web/Modules/ModulesDashboardTests.cs` with TestServer, custom paths, protected fragments, and handlers that fail if inspection constructs them. | Yes | 2026-12-16 |

**Exit** TEST-007 passes. A host with modules and no contract registrations can use Overview. A failed contract read leaves the module list intact.

### Implementation Phase 6

- **GOAL-006** Verify the two features independently with existing test hosts. Use WeatherFiesta for the end-to-end example in phase 7.
- **Prerequisites** Phases 2, 4, and 5.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-028 | Use the existing module fixtures in FILE-006 to separate public contract types from implementations. Verify multiple interfaces, subscriptions and notifications with no subscribers. | Yes | 2026-12-16 |
| TASK-029 | In the lookup tests, check forwarding to Requester for both single and batch queries. Cover missing IDs, empty input, duplicates, cancellation and project-specific results. | Yes | 2026-12-16 |
| TASK-030 | In the consumer tests, verify direct dependencies, an indirect caller, unattributed consumers and a replaced service. | Yes | 2026-12-16 |
| TASK-031 | Register the provider and consumer in both orders. Verify that each service provider sees its own registrations. | Yes | 2026-12-16 |
| TASK-032 | Exercise the optional subscriber behavior with a disabled subscriber and check deferred delivery under an EF Core transaction without module discovery. | Yes | 2026-12-16 |
| TASK-033 | Exercise Overview and Contracts through TestServer, including a consumer that throws on construction. Check filtering and links by full contract identity. | Yes | 2026-12-16 |

**Exit** TEST-001 through TEST-007 cover the framework behavior. The remaining proof uses the existing weather API, tests and dashboard.

### Implementation Phase 7

- **GOAL-007** Give WeatherFiesta a second module and demonstrate how a paid API user's access changes after an administrator updates their subscription.
- **Prerequisites** Phases 2, 4, and 5. This phase can proceed independently of phase 6.

Core owns weather, city follows, and profiles. Subscriptions owns the plans, [subscription service](../examples/WeatherFiesta/WeatherFiesta.Subscriptions/Application/Services/UserSubscriptionService.cs), and [subscription endpoints](../examples/WeatherFiesta/WeatherFiesta.Presentation.Web.Server/Modules/Subscriptions/Endpoints/SubscriptionEndpoints.cs). Core decides which weather operations those plans allow.

| Provider | Public contract | Direct consumer and observable effect |
|---|---|---|
| Subscriptions | Pull `ISubscriptionContract.GetCurrentAsync` | Core reads the signed-in user's current limits and permissions before serving weather features. |
| Subscriptions | Push `SubscriptionChangedNotification` | Core checks whether the user's saved cities exceed a new limit. It reports the excess without removing cities. |
| Core | Push `UserDeletedNotification` | Subscriptions handles an administrator's committed user deletion and removes the associated subscription if present. |

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-034 | Pin the existing behavior in the WeatherFiesta test projects. Cover [plan creation, reactivation and export](../examples/WeatherFiesta/WeatherFiesta.IntegrationTests/Modules/Core/Application/ApplicationQueryTests.cs), the separate forecast CSV endpoint, inactive plans, admin authorization, and the difference between self-service soft deletion and admin deletion. Run the existing suites in TEST-009 and TEST-010 to capture a baseline before moving code. | Yes | 2026-12-16 |
| TASK-035 | Add the non-packable projects in FILE-009 to `bITdevKit.slnx`. Register both modules in the existing web host. Use `BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.<ModuleName>` for public types and the existing `Application.Modules.<ModuleName>` namespace pattern for handlers. Each module references both Contracts projects and has no reference to the other implementation. Keep both Contracts projects independent. | Yes | 2026-12-16 |
| TASK-036 | Move `UserSubscription`, plan details, statuses, billing cycles, specifications, EF configuration, repository and ActiveEntity registration, and subscription seeding to Subscriptions. Give `SubscriptionsDbContext` its own schema in the host's SQL Server database. Remove the subscription mapping and seed writes from Core. Initialize the Subscriptions table alongside Core and seed missing accounts independently of any old Core plan rows. Update the isolated SQL Server fixture and its reset path for both contexts. | Yes | 2026-12-16 |
| TASK-037 | Move `UserSubscriptionService`, subscription queries, admin update, models, mapping, and `SubscriptionEndpoints` into their corresponding Subscriptions layers. Retain the existing `/api/core/users/subscription` and `/api/core/admin/subscriptions` routes and policies. Implement `ISubscriptionContract : IModuleContract` with `Task<Result<SubscriptionInfo>> GetCurrentAsync(CancellationToken cancellationToken = default)`. Delegate through Requester to a local query using `ICurrentUserAccessor`. Keep existing Free provisioning and reactivation inside Subscriptions. Return an immutable `SubscriptionInfo` with `PlanName`, `MaxCities`, `MaxForecastDays`, `AllowsComparison`, and `AllowsExport`. Omit billing details. | Yes | 2026-12-16 |
| TASK-038 | Register a scoped `WeatherAccessService` in Core Application that injects `ISubscriptionContract` and maps the DTO to local weather limits. Use it in `CityCreateCommand`, `CityWeatherQuery`, `CityCompareQuery`, and `CityExportQuery`. Move the forecast export check from [CityEndpoints](../examples/WeatherFiesta/WeatherFiesta.Presentation.Web.Server/Modules/Core/Endpoints/CityEndpoints.cs) into a Core Application query and remove the duplicate subscription helper. Preserve unlimited cities, forecast clamping, and access failures. Never grant paid access on a failed lookup. | Yes | 2026-12-16 |
| TASK-039 | Apply `[HandlerDatabaseTransaction(contextName: "Subscriptions")]` to `AdminUserSubscriptionUpdateCommand`. When the plan or status changes, schedule `SubscriptionChangedNotification` with the user ID, active flag, and new city limit via `PublishAfterCommitAsync`. Propagate scheduling failure. In Core, derive `SubscriptionChangedHandler` from `NotificationHandlerBase<SubscriptionChangedNotification>`. For an active, finite limit, count the user's active cities and log a structured warning only when the count exceeds the limit. Omit identifying data. Every access check still uses Pull. | Yes | 2026-12-16 |
| TASK-040 | Replace direct subscription deletion in [AdminUserDeleteCommand](../examples/WeatherFiesta/WeatherFiesta.Core/Application/Commands/AdminUserDeleteCommand.cs) with an ID-only `UserDeletedNotification`. Schedule it only after successful deletes within `[HandlerDatabaseTransaction(contextName: "Core")]` and propagate scheduling failure. Make `UserDeletedHandler` in Subscriptions idempotent. Leave self-service soft deletion unchanged. In the web host, add `SubscriptionsModule` beside `CoreModule`. Each module calls `AddModuleContracts` once with its own Contracts and Application markers. Use the existing Requester and Notifier registrations and add the subscriber scope behavior. | Yes | 2026-12-16 |
| TASK-041 | Extend the weather tests in FILE-008 with the contract and delivery checks in TEST-008 through TEST-010. Run both suites. Extend `WF/WeatherFiesta-REST.http` and `WF/WeatherFiesta-README.md` with a repeatable exercise using one seeded user. Try export on Free, switch to Basic as an administrator, retry as the user, then downgrade with four saved cities. Check the warning in the logs and the three registered relationships on the Modules page. Keep sample-specific instructions and evidence outside public guides and MCP guidance. | Yes | 2026-12-16 |

**Exit** TEST-008 through TEST-010 pass. The same weather API denies export on Free and allows it on Basic. Downgrading to Free with four cities leaves all four intact, emits one warning, and denies the next export. Both modules appear on the dashboard with the three relationships above. Core uses the public contract for subscription access.

### Implementation Phase 8

- **GOAL-008** Publish consistent developer and agent guidance and verify the release.
- **Prerequisites** Use fictional data for screenshots and published examples. Reference text may start after the corresponding API phases. Complete phases 6 and 7 before the final release check.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-042 | Update `docs/features-modules.md` Appendix B and `docs/site/decisions-module-communication.md`. Cover opt-in migration from manual registration, assembly markers, reciprocal reads, narrow interfaces, lookup conventions, standard DI overrides, payload choices, subscriber scope, and inspection. Preserve the guide's Appendix B link and add the dashboard link. Keep code samples free of using directives. | Yes | 2026-12-16 |
| TASK-043 | Update `docs/features-requester-notifier.md`, `docs/features-application-events.md`, and `docs/site/decisions-requester-vs-notifier.md`. Demonstrate scheduling without modules. Distinguish acceptance from delivery, externally owned transactions, caller cancellation, rollback, and failures after commit. Include immediate publication after an application-owned commit. | Yes | 2026-12-16 |
| TASK-044 | Update `docs/features-presentation-dashboard.md` with key, paths, both tabs, reciprocal navigation, unavailable states, and direct discovery limits. Add current fictional-data captures `docs/assets/dashboard/modules-overview.png` and `modules-contracts.png` and update that directory's README. Confirm the guide remains discoverable from `docs/site/guides.md` and `mkdocs.yml`. | Yes | 2026-12-16 |
| TASK-045 | In `CLI/McpGuidanceTools.cs`, update `module_communication`, `modules`, `requester_notifier`, `application_events`, and `dashboard`. Preserve existing IDs, aliases, and `bdk_docs_get` follow-ups. Extend matching for registration, reciprocal reads, contract consumers, the Modules page, and deferred publication. Align `CLI/McpToolCatalog.cs` and `docs/features-cli-mcp.md` with the implemented API. Rebuild the embedded references via the existing `docs/public-documentation.props` inputs. | Yes | 2026-12-16 |
| TASK-046 | Extend `PT/Cli/McpModuleCommunicationGuidanceTests.cs` for catalog and schema agreement, exact topic lookup, natural-language matching, both publication methods, the built-in page, and offline retrieval of updated embedded examples. Run TEST-011 and TEST-012. | Yes | 2026-12-16 |
| TASK-047 | Run TEST-013. Reconcile results with all rows of the [acceptance criteria](../docs/specs/spec-common-modules-contracts.md#acceptance-criteria). Record commands, failures, skipped checks, and any remaining gaps. Update plan completion dates and the specification's status only after verification. | Yes | 2026-12-16 |

**Exit** TEST-011 and TEST-012 pass. Record the results of TEST-013 and resolve any regressions. The implementation, example, public documentation, and embedded guidance describe the same release.

## 3. Alternatives

- **ALT-001** Per-contract registration or assembly-name matching would require repeated edits or depend on project naming. Two type markers give the provider explicit assembly references.
- **ALT-002** A hierarchy of single and batch lookup interfaces adds types for uncommon cases. A custom `IModuleContract` can expose the exact operation required.
- **ALT-003** Publishing immediately when no supported transaction exists can expose uncommitted changes. A failed scheduling result makes that choice explicit.
- **ALT-004** Recursive constructor traversal can imply relationships that never execute. Direct dependencies provide an inspectable scope without runtime instrumentation.
- **ALT-005** A second paid-access model would duplicate WeatherFiesta's plan data and leave two places to check permissions. Subscriptions owns all four plans in its own schema.

## 4. Dependencies

- **DEP-001** Use [global.json](../global.json), [Directory.Build.props](../Directory.Build.props), and [Directory.Packages.props](../Directory.Packages.props) for the SDK, language, and package versions. Keep existing framework package boundaries.
- **DEP-002** `Common.Utilities` already references `Common.Abstractions` and `Common.Results`. `Common.Modules` references `Common.Utilities`. Place the lookup interface with its Result dependency and keep EF integration downstream of the Notifier API.
- **DEP-003** The per-host registry exists before `IModule.Register`. Service and handler registrations can arrive after it. Use [ModuleBuilderContext](../src/Common.Modules/ModuleBuilderContext.cs) and [ModuleExtensions](../src/Common.Modules/ModuleExtensions.cs) for composition and cleanup.
- **DEP-004** The existing [transaction behavior](../src/Infrastructure.EntityFramework/Requester/DatabaseTransactionPipelineBehavior.cs) owns the retry boundary. [NotifierDetachedExecutor](../src/Common.Utilities/Requester/NotifierDetachedExecutor.cs) supplies the shutdown-token and option-copy conventions. The plan does not require detached execution.
- **DEP-005** Reuse the dashboard shell, shared controls, and [existing Modules icon](../docs/assets/features/modules.svg). Use TestServer for endpoint tests and the existing SQLite provider for transaction coverage.

## 5. Files

The task tables name the specific files under these roots. A new filename adjacent to a qualified path uses the same directory.

| ID | Root or abbreviation | Scope |
|---|---|---|
| FILE-001 | `src/Common.Abstractions/`, `CU` = `src/Common.Utilities/` | Marker, lookup API, Notifier API, scoped scheduling context, and builder |
| FILE-002 | `CM` = `src/Common.Modules/` | Discovery, metadata, registry, and subscriber scope |
| FILE-003 | `EF` = `src/Infrastructure.EntityFramework/` | Requester transaction integration |
| FILE-004 | `PW` = `src/Presentation.Web/`, `MD` = `src/Presentation.Web/Modules/Dashboard/` | Page plugin, projections, RazorSlices, and embedded icon |
| FILE-005 | `CT` = `tests/Common.UnitTests/`, `IT` = `tests/Infrastructure.IntegrationTests/` | Lookup and deferred publication tests |
| FILE-006 | `PT` = `tests/Presentation.UnitTests/`, `tests/Presentation.UnitTests.ModulesFixtures/` | Composition, pipeline, dashboard, and CLI tests |
| FILE-007 | `CLI` = `src/Presentation.Cli/Mcp/`, `docs/`, `docs/site/`, `docs/assets/dashboard/` | Agent guidance, references, guides, and illustrations |
| FILE-008 | `examples/WeatherFiesta/WeatherFiesta.IntegrationTests/Modules/` | Use the existing SQL Server fixture and application test host. Cover module registration and delivery in [ModuleCommunicationTests](../examples/WeatherFiesta/WeatherFiesta.IntegrationTests/Modules/Subscriptions/ModuleCommunicationTests.cs). |
| FILE-009 | `WF` = `examples/WeatherFiesta/`, `bITdevKit.slnx` | Add `WeatherFiesta.Core.Contracts` and `WeatherFiesta.Subscriptions.Contracts`. Give `WeatherFiesta.Core` and `WeatherFiesta.Subscriptions` their own `Application/`, `Domain/` and `Infrastructure/` folders. Keep `Modules/Subscriptions/` beside `Modules/Core/` in the host and tests. Update both module registrations, `Program.cs`, host settings, test fixtures, the sample README and HTTP requests. |

## 6. Testing

Run each command from the repository root. Keep deliberate registration failures in isolated test hosts.

| ID | Verification | Observable result |
|---|---|---|
| TEST-001 | `dotnet test tests/Common.UnitTests/Common.UnitTests.csproj --filter FullyQualifiedName~LookupContractTests` | Each operation forwards once. A missing ID, empty collection, duplicates, and project-specific results survive unchanged. |
| TEST-002 | `dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj --filter FullyQualifiedName~Web.Modules` | Verify generic, type-pair and collection overloads, invalid marker lists, nested owner restoration, scope lifetimes, marker-only contracts, Push-only providers, repeat registration, invalid mapping failures, registration rollback, optional injection, service replacement, and host isolation. |
| TEST-003 | Run the same suite with `--filter FullyQualifiedName~ModuleScopeNotificationHandlerBehaviorTests`. | Enabled and unknown handlers execute. A disabled handler is skipped without failing publication. Removing the behavior restores existing behavior. |
| TEST-004 | `dotnet test tests/Common.UnitTests/Common.UnitTests.csproj --filter FullyQualifiedName~DeferredNotificationTests` followed by the same command with `--filter FullyQualifiedName~Notifier` | Immediate calls and old implementations still work. Scheduling outside an owner fails. Independent scopes and simultaneous flows cannot exchange pending notifications. |
| TEST-005 | `dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter FullyQualifiedName~DeferredNotificationTransactionTests` | Test successful commit, nested reuse, external ownership, independent transactions, rollback, failure without explicit rollback, and a forced retry. Only a committed attempt publishes. |
| TEST-006 | Use the TEST-005 suite with controlled cancellation and two pending notifications. | Pre-commit abandonment publishes nothing. After commit, cancellation of the caller leaves dispatch active. Verify shutdown and missing-lifetime cases. A failed result or exception logs correlation and leaves the next entry and original success intact. |
| TEST-007 | `dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj --filter FullyQualifiedName~Dashboard` | Exercise both tabs and fragments with custom paths, denied access, hidden navigation, missing registry, no modules, no contracts, no matches, failed metadata reads, collisions, and long type names. Verify no business service activation. |
| TEST-008 | `dotnet test examples/WeatherFiesta/WeatherFiesta.IntegrationTests --filter FullyQualifiedName~ModuleCommunicationTests` | Register Core and Subscriptions in both orders. Check the provider, direction and direct consumer of the plan lookup, plan change and user deletion. Verify export access and the effect of a committed downgrade. |
| TEST-009 | `dotnet test examples/WeatherFiesta/WeatherFiesta.UnitTests/WeatherFiesta.UnitTests.csproj` | Verify plan-to-limit mapping, missing and inactive plans, failed lookups, unlimited cities, and limits just below, at, and above the saved count. Check that each module compiles its layers into one assembly and references only public contracts across modules. |
| TEST-010 | Check Docker availability for the [SQL Server fixture](../examples/WeatherFiesta/WeatherFiesta.IntegrationTests/Modules/Core/WeatherFiestaApplicationFactory.cs). Run `dotnet test examples/WeatherFiesta/WeatherFiesta.IntegrationTests/WeatherFiesta.IntegrationTests.csproj`. | Verify fresh schema creation, repeat seeding, retained API behavior, and the Free → Basic → Free flow. Assert one reaction after commit, none on rollback, and current access even if the warning handler fails. Verify admin deletion, repeat delivery, and self-service deletion. Match the dashboard consumers to `WeatherAccessService`, `SubscriptionChangedHandler`, and `UserDeletedHandler`. |
| TEST-011 | `dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj --filter FullyQualifiedName~Cli` | Topic and question lookup return current examples and embedded references without network or repository access. |
| TEST-012 | Inspect Overview and Contracts in a local host. Keep documentation captures fictional. Run `pwsh -File ./docs/site/scripts/build-pages.ps1`. | Verify keyboard navigation, themes, narrow widths, filter reset, refresh, deep links, and return navigation. Validate the built guide links, Appendix B anchor, dashboard images, and final API snippets. |
| TEST-013 | Run `dotnet build bITdevKit.slnx`, then the **Solution - tests (unit)** and **Solution - tests (integration)** tasks in [tasks.json](../.vscode/tasks.json). Check fixture prerequisites first. Run `git diff --check`. | Record all results, including the WeatherFiesta checks in TEST-008 through TEST-010. Resolve regressions and report any infrastructure limitations before marking the work complete. |

Use the following mapping when checking the specification. A filtered run that discovers zero tests does not satisfy its check.

| Specification area | Implementation | Verification |
|---|---|---|
| Discovery | TASK-004 through TASK-007 | TEST-002 |
| Contract shape | TASK-001 through TASK-003, TASK-005 | TEST-001, TEST-002 |
| Dependency injection | TASK-006, TASK-011 | TEST-002 |
| Pull | TASK-002, TASK-029, TASK-037, TASK-038 | TEST-001, TEST-008 through TEST-010 |
| Push | TASK-005, TASK-010, TASK-030, TASK-039, TASK-040 | TEST-003, TEST-008, TEST-010 |
| Scheduling | TASK-012 through TASK-019 | TEST-004, TEST-005 |
| Cancellation | TASK-014, TASK-015, TASK-019 | TEST-006 |
| Publication failure | TASK-015, TASK-019, TASK-020 | TEST-006 |
| Reciprocal dependencies | TASK-031, TASK-035 through TASK-041 | TEST-008 through TEST-010 |
| Registry | TASK-004, TASK-007 through TASK-009 | TEST-002 |
| Dashboard | TASK-021 through TASK-027, TASK-041 | TEST-007, TEST-008, TEST-010 |
| Access and rendering | TASK-022, TASK-025 through TASK-027 | TEST-007, TEST-012 |
| Independent adoption | TASK-011, TASK-016, TASK-020, TASK-023 | TEST-002, TEST-004, TEST-005, TEST-007 |
| Guides and reference docs | TASK-042 through TASK-044 | TEST-012 |
| MCP guidance | TASK-045, TASK-046 | TEST-011 |

### Verification on 2026-12-16

The checks ran sequentially on Linux with .NET SDK 10.0.404. The solution restore used the local NuGet package cache. The final solution uses WeatherFiesta as the sole example of this feature. Test runs used the built projects with `--no-build --no-restore` or rebuilt the targeted project first.

| Check | Result |
|---|---|
| `dotnet build bITdevKit.slnx --no-restore -m:3` | Passed with analyzers enabled, zero errors and zero warnings. |
| Solution unit test groups under `tests/` | 11,608 passed after targeted reruns, 30 skipped. The first run had five failures in Infrastructure profiling and cache tests. The affected tests passed unchanged on rerun. |
| Solution integration test groups under `tests/` | Application passed 303 tests and Domain passed 43. Infrastructure initially passed 2,639, skipped 165 and failed 815. Two passed on rerun after creating the SQL plan output directory and retrying a SQL Server timeout. All 813 remaining failures also occurred on the original commit. |
| `dotnet test tests/Infrastructure.IntegrationTests --filter <affected-tests>` | Compared the failed cases with a clean archive of `42754d07c`. All 813 test names and error messages matched. They cover the shared `Suppliers` table mapping (786), duplicate `PostStatus` ID (18), Active Entity and LiteDB assertions (7) and Azure Table concurrency (2). All nine deferred transaction tests passed. |
| `dotnet test examples/WeatherFiesta/WeatherFiesta.UnitTests` | All 90 tests passed. The baseline had 82 tests. |
| `dotnet test examples/WeatherFiesta/WeatherFiesta.IntegrationTests` | All 140 baseline tests passed. After extraction, 143 of 144 passed in the full run. The profiling overlay test passed on rerun. After adding the marker overloads and removing the legacy table transfer, 21 focused tests passed. These covered both registration orders, the API flow, rollback, seeding, deletion, Active Entity and the protected dashboard. |
| Registration overloads and offline guidance | Built `Common.Modules` and `Presentation.Cli` with no warnings or errors. The first Presentation build was interrupted. The focused run of `Web.Modules` and `McpModuleCommunicationGuidanceTests` passed all 51 tests with project dependencies already built. MkDocs rendered the collection example in the guide and Appendix B. |
| Dashboard and guidance | Verified both routed views, keyboard expansion, navigation in both directions, filter reset, refresh, a 390-pixel viewport, and dark and light themes. CLI tests covered offline guidance. |
| `pwsh -File docs/site/scripts/build-pages.ps1` | MkDocs, DocFX and the API index regression check passed. Verified guide links, Appendix B, the Modules section and both images in the generated site. The build reported existing XML comment warnings and a link warning in the copied dashboard asset notes. |
| `git diff --check` | Passed. Verified the solution references and local documentation links. |

## 7. Risks & Assumptions

- **RISK-001** Taking a snapshot during provider registration misses later consumers. Test both registration orders and a late replacement. Keep contract ownership tied to the registering module.
- **RISK-002** An ambient collection can leak across retries, sibling requests, or nested transactions. Isolate each owner and attempt, close abandoned bindings, and detach a committed batch exactly once.
- **RISK-003** A failure after commit can trigger duplicate writes if it escapes into the execution strategy. Drain only after that strategy returns and test a throwing subscriber.
- **RISK-004** Factories, service location, and indirect callers can hide dependencies. Label the view **Registered dependencies**. Preserve known consumer types under **Unknown module** when ownership is unresolved.
- **RISK-005** The process can exit after commit and before delivery. Document this limit and keep scheduling success distinct from delivery.
- **RISK-006** WeatherFiesta preserves local SQL Server data between restarts. Two calls to `EnsureCreated` against one database can leave a schema missing. Create the Subscriptions table when missing. A second startup should keep plans already in the new schema. Keep destructive resets confined to test-owned databases.
- **RISK-007** A missed user-deletion notification can leave a subscription behind. Document that limitation in the sample, test a repeated notification, and surface handler failures in the existing logs. Do not rely on notification delivery for access checks or guaranteed account erasure.
- **ASSUMPTION-001** WeatherFiesta is the only runnable example for this feature. Customers, Orders and Billing are fictional examples for the guides and dashboard captures.
- **ASSUMPTION-002** The implementation uses a scoped scheduling context and a lazy, per-host registry snapshot. These are implementation choices. The observable contracts and acceptance tests govern any later simplification.

## 8. Related Specifications / Further Reading

- [Module Contracts, Deferred Notifications, and the Modules Dashboard](../docs/specs/spec-common-modules-contracts.md)
- [Clean architecture](../docs/adr/0001-clean-onion-architecture.md), [modular monolith architecture](../docs/adr/0003-modular-monolith-architecture.md), and [Requester and Notifier](../docs/adr/0005-requester-notifier-mediator-pattern.md)
- [Appendix B in Modules](../docs/features-modules.md#appendix-b-inter-module-communication-using-contracts) and [the communication decision guide](../docs/site/decisions-module-communication.md)
- [Requester and Notifier reference](../docs/features-requester-notifier.md), [dashboard reference](../docs/features-presentation-dashboard.md), and [CLI MCP guidance](../docs/features-cli-mcp.md#inter-module-communication-guidance)
