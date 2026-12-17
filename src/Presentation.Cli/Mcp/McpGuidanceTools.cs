namespace BridgingIT.DevKit.Cli;

using System.Text.Json;
using BridgingIT.DevKit.Common;

/// <summary>
/// Provides curated DevKit implementation guidance to MCP clients.
/// </summary>
/// <example>
/// <code>
/// var response = new McpGuidanceTools().Get(arguments);
/// </code>
/// </example>
public sealed class McpGuidanceTools
{
    private static readonly IReadOnlyDictionary<string, GuidanceTopic> Topics =
        new Dictionary<string, GuidanceTopic>(StringComparer.OrdinalIgnoreCase)
        {
            ["jobs"] = new(
                "jobs",
                "Implement durable background jobs with definitions, triggers, history and runtime verification.",
                "docs/features-jobs.md",
                [
                    "Read the Jobs documentation before editing.",
                    "Locate existing job definitions, handlers and module registration in the project.",
                    "Add the job definition and handler in the owning module/application boundary.",
                    "Register triggers or scheduling in the same feature setup path used by existing jobs.",
                    "Add focused tests for handler behavior and registration.",
                    "Run the app and verify with bdk_jobs_list and bdk_jobs_runs."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_jobs_list",
                    "bdk_jobs_runs"
                ],
                "Use bdk_docs_search for 'jobs', inspect existing jobs, implement the new job, then verify with bdk_jobs_list."),
            ["messaging"] = new(
                "messaging",
                "Implement asynchronous broker messages with retained-message diagnostics and safe operations.",
                "docs/features-messaging.md",
                [
                    "Read the Messaging documentation before changing message flow.",
                    "Find existing message contracts, handlers, publisher usage and module registration.",
                    "For messages between modules in one host, see module_communication. Add WithSubscription pairs to the host's shared messaging builder.",
                    "Keep message contracts small and version-tolerant.",
                    "Add handler tests around idempotency, failure behavior and side effects.",
                    "Open Messaging Overview to inspect WithSubscription registrations grouped by message type, even without modules or a message store. Module names appear when known. For brokers with IMessageBrokerService, also inspect bdk_messages_summary, bdk_messages_subscriptions and retained messages."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_messages_summary",
                    "bdk_messages_subscriptions"
                ],
                "Use the docs to match message/handler conventions, then verify the runtime advertises messaging subscriptions."),
            ["queueing"] = new(
                "queueing",
                "Implement single-consumer queued work with retained queue diagnostics and retry/archive workflows.",
                "docs/features-queueing.md",
                [
                    "Read the Queueing documentation before adding queue processors.",
                    "Find existing queue message contracts, handlers and queue registration.",
                    "Choose a unique short message type name in the host. Declare one WithSubscription<TMessage, THandler>() per queue message type. Multiple workers can process items, and retries can repeat work.",
                    "For queued work between modules, see module_communication. Keep the public queue message in the provider's Contracts assembly and the handler in the consumer's Application layer.",
                    "Inspect Queueing Overview for handlers and known modules. Declared only means the host has a subscription without a matching broker report.",
                    "Add tests for handler success, failure and retry-safe behavior.",
                    "Run the app and inspect bdk_queueing_summary, bdk_queueing_subscriptions and bdk_queueing_waiting."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_queueing_summary",
                    "bdk_queueing_subscriptions"
                ],
                "Use docs first, align queue naming with the project, then verify queue subscriptions at runtime."),
            ["orchestration"] = new(
                "orchestration",
                "Implement long-running stateful workflows with durable state, signals, timers and investigation support.",
                "docs/features-orchestrations.md",
                [
                    "Read the Orchestrations documentation before adding workflow state.",
                    "Find existing orchestration definitions, states, activities, signals and timers.",
                    "Model explicit state transitions and idempotent activity behavior.",
                    "Add tests for signals, timers, transitions and failure paths.",
                    "Run the app and inspect bdk_orchestrations_list and orchestration details."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_orchestrations_list",
                    "bdk_orchestrations_instance_details"
                ],
                "Use docs to model the workflow shape, then verify active/runtime instances with orchestration tools."),
            ["pipelines"] = new(
                "pipelines",
                "Implement structured multi-step in-process workflows with observable steps and focused tests.",
                "docs/features-pipelines.md",
                [
                    "Read the Pipelines documentation before adding steps.",
                    "Find existing pipeline context, step and registration patterns.",
                    "Keep each step focused, deterministic and independently testable.",
                    "Add tests for step ordering, context changes and error handling.",
                    "Use logs and project diagnostics to verify runtime behavior when the pipeline runs."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_logs_query",
                    "bdk_errors_recent"
                ],
                "Use docs to match the pipeline structure, then verify execution through logs or project-owned diagnostics."),
            ["profiling"] = new(
                "profiling",
                "Instrument logical operations and HTTP requests with bounded recordings, aggregate segments and typed metadata while preserving business behavior.",
                "docs/features-profiling.md",
                [
                    "Read the Operation and Request setup and Enrichment and segments sections of the Profiling documentation. Operation Profiling records application work; Runtime Profiling separately samples process CPU, memory and GC.",
                    "Find the existing AddProfiling(...).WithOperationProfiling() registration, provider and feature-owned profiling behaviors. WithRequestProfiling() adds the optional HTTP adapter; application recordings do not need a Runtime session.",
                    "Choose the outer business boundary that owns the operation. HTTP middleware owns selected requests, so enrich that owner and add segments. Reusable services and behaviors should use JoinOrStartAsync to join the current operation or own one root when called independently; use RunOperationAsync or BeginOperation for deliberately independent roots.",
                    "Use stable operation kinds and keys, such as catalog:refresh or a route template. Keep dimensions useful for filtering, such as storage location, container, category or operation name; do not use entity IDs, execution IDs, correlation IDs, per-file paths or blob keys as dimensions.",
                    "Time meaningful work with RunSegmentAsync or BeginSegment, and nest through the owning scope. Repeated case-insensitive full paths aggregate invocation counts and total/self durations. Parallel durations can overlap; recordings do not retain exact invocation order or invocation percentiles.",
                    "Prefer delegate helpers to observe completion, exceptions and cancellation while preserving the business result. For IResult-returning work, pass OperationProfilingHelpers.ClassifyResult as the classifier so a failed result is not reported as success.",
                    "Dispose every manual scope and explicitly call Complete, Fail or Cancel. Disposing an uncompleted scope records incomplete evidence. Root and segment outcomes are separate; a failed child does not automatically make its caller fail.",
                    "Keep correlation IDs in lookup metadata. When owning an independent root, pass CorrelationId.Current through OperationProfilingStartRequest.CorrelationId where available; an execution boundary clears inherited profiling ownership, so correlation should be propagated explicitly.",
                    "Use typed SetDimension values and finite numeric SetMeasurement values with units. For repeated segment measurements choose a compatible MeasurementAggregation. Avoid request bodies, credentials, result payloads and raw exception stacks in metadata.",
                    "Recording is synchronous and nonblocking: completed captures enter a bounded queue and a periodic writer persists them. Retention, sampling, capture limits and queue loss can leave absent or partial evidence; an execution ID is not a persistence receipt. Queries do not force a flush.",
                    "Respect disabled capture and explicit suppression. HTTP blacklists and request sampling govern only automatic HTTP recordings; reusable business behaviors can start their own operations when no operation exists. Reuse existing profiling behaviors instead of measuring the same boundary twice. Independent worker entry points may use BeginSafeExecutionBoundary; do not clear suppression in ordinary nested business calls.",
                    "Use bdk_api_search and bdk_api_get to confirm IOperationProfiler, OperationProfilingHelpers and scope signatures. Test success, failed IResult values, cancellation, repeated/nested segments and business execution with capture disabled. When a runtime is available, verify with bdk_profiling_query, bdk_profiling_details, bdk_profiling_insights and bdk_profiling_compare."
                ],
                [
                    "bdk_docs_search", "bdk_docs_get", "bdk_api_search", "bdk_api_get",
                    "bdk_profiling_query", "bdk_profiling_details", "bdk_profiling_insights", "bdk_profiling_compare",
                    "bdk_investigate_correlation"
                ],
                "Read the profiling docs and exact API signatures, inspect existing capture registration and ownership, then add stable operations, aggregate segments and bounded metadata. Preserve results, exceptions and cancellation. Validate focused tests; use the profiling runtime tools only when an application is running.",
                [
                    new("Enable operation recordings; add HTTP capture only when needed", """
                        builder.Services.AddProfiling(options => options.Enabled(builder.Environment.IsDevelopment()))
                            .WithOperationProfiling()
                            .WithRequestProfiling(); // Optional HTTP adapter.
                        """),
                    new("Join the current operation or own one root, and classify Result failures", """
                        // Inside an application service; loadAsync is the existing business delegate.
                        return await profiling.JoinOrStartAsync(
                            new OperationProfilingStartRequest
                            {
                                Key = "catalog:load",
                                Kind = "Service",
                                CorrelationId = CorrelationId.Current
                            },
                            async (scope, token) =>
                            {
                                scope.SetDimension("storage.location", "catalog");
                                return await scope.RunSegmentAsync("Read", (_, ct) => loadAsync(ct), token,
                                    value => OperationProfilingHelpers.ClassifyResult(value));
                            },
                            cancellationToken,
                            value => OperationProfilingHelpers.ClassifyResult(value));
                        """),
                    new("Explicit outcomes for a manual root and segment", """
                        using var operation = profiling.BeginOperation(new OperationProfilingStartRequest
                        {
                            Key = "catalog:refresh", Kind = "Service", CorrelationId = CorrelationId.Current
                        });
                        using var segment = operation.BeginSegment("Read");
                        try
                        {
                            await loadAsync(cancellationToken);
                            segment.Complete();
                            operation.Complete();
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            segment.Cancel();
                            operation.Cancel();
                            throw;
                        }
                        catch (Exception exception)
                        {
                            segment.Fail(exception);
                            operation.Fail(exception);
                            throw;
                        }
                        """)
                ]),
            ["caching"] = new(
                "caching",
                "Use the DevKit caching abstraction for bounded in-process cache access without leaking implementation details.",
                "docs/common-caching.md",
                [
                    "Read the Caching documentation before adding cache usage.",
                    "Locate existing cache registrations and cache key conventions in the project.",
                    "Keep cached values bounded, serializable when needed and safe to evict.",
                    "Put cache access at application or infrastructure boundaries, not inside domain models.",
                    "Add tests for cache hit, miss and invalidation behavior where the cache changes observable behavior."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use bdk_docs_search for 'caching', inspect existing cache conventions, then add focused cache behavior tests."),
            ["mapping"] = new(
                "mapping",
                "Map between domain, application and presentation models explicitly using the DevKit mapping conventions.",
                "docs/common-mapping.md",
                [
                    "Read the Mapping documentation before adding model conversions.",
                    "Find existing mapper registrations and mapping profile patterns.",
                    "Keep mapping at boundaries and avoid putting mapping concerns into domain types.",
                    "Prefer explicit tests for non-trivial mappings, especially enum, id and nested value conversions.",
                    "Run the relevant unit tests after adding or changing mapping behavior."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the mapping docs to match boundary mapping conventions before adding DTO or API model conversions."),
            ["serialization"] = new(
                "serialization",
                "Use shared serialization abstractions and JSON conventions consistently across application boundaries.",
                "docs/common-serialization.md",
                [
                    "Read the Serialization documentation before adding serializer usage.",
                    "Locate existing serializer registrations and configured JSON options.",
                    "Keep serialized contracts stable and avoid persistence-breaking shape changes.",
                    "Use shared serializer abstractions instead of ad hoc JsonSerializer calls when the codebase already uses them.",
                    "Add tests for compatibility-sensitive payloads and polymorphic or value-object serialization."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the serialization docs to align JSON contracts and serializer abstractions before editing payload code."),
            ["utilities"] = new(
                "utilities",
                "Reuse shared DevKit utility building blocks for clocks, ids, hashing, cloning, resilience and activity helpers.",
                "docs/common-utilities.md",
                [
                    "Read the Utilities documentation before creating a new helper.",
                    "Search for an existing utility that already covers the behavior.",
                    "Keep utilities small, deterministic and independent of feature-specific application logic.",
                    "Prefer dependency-injected abstractions for time, ids and environment-sensitive behavior.",
                    "Add focused tests for edge cases because utilities tend to become widely reused."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the utilities docs before adding helpers, and prefer existing utilities over local one-off implementations."),
            ["commands_queries"] = new(
                "commands_queries",
                "Implement application use cases as focused commands, queries and handlers with clear boundaries.",
                "docs/features-application-commands-queries.md",
                [
                    "Read the Commands and Queries documentation before adding an application use case.",
                    "Decide whether the use case changes state, reads state or coordinates both through separate handlers.",
                    "Keep domain rules in the domain and orchestration/application decisions in the handler.",
                    "Use requester pipeline behaviors for validation, logging or cross-cutting concerns.",
                    "Add handler tests that cover success, validation failure and important side effects."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the commands/queries docs to shape the handler, then verify tests around the use-case boundary."),
            ["application_events"] = new(
                "application_events",
                "Publish and handle application-layer events through notifier flows with explicit outcomes.",
                "docs/features-application-events.md",
                [
                    "Read the Application Events documentation before adding event publication.",
                    "Use application events for application-level integration or coordination, not domain invariants.",
                    "Keep event payloads stable and small.",
                    "Use INotifier.PublishAfterCommitAsync inside the EF Core Requester transaction behavior. Check the scheduling result. Without an owned transaction, call PublishAsync after your own commit. Neither method requires modules.",
                    "Handle idempotency and failure behavior explicitly in event handlers.",
                    "Add tests for event publication and handler behavior where the event changes observable state."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the application events docs to choose event shape, handler registration and notifier behavior."),
            ["activeentity"] = new(
                "activeentity",
                "Use ActiveEntity for entity-centric persistence convenience while preserving Result-driven outcomes.",
                "docs/features-domain-activeentity.md",
                [
                    "Read the ActiveEntity documentation before adding entity-centric persistence.",
                    "Confirm ActiveEntity is the right fit instead of a repository or use-case handler.",
                    "Keep business invariants in the domain model and persistence concerns behind the provider.",
                    "Use Result outcomes for recoverable failures.",
                    "Add tests for persistence-facing behavior and domain state transitions."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the ActiveEntity docs to decide whether this pattern fits before adding persistence behavior."),
            ["domain_events"] = new(
                "domain_events",
                "Capture business-significant domain events inside aggregates and publish side effects outside the model.",
                "docs/features-domain-events.md",
                [
                    "Read the Domain Events documentation before adding event emission.",
                    "Raise events only for facts that happened in the domain.",
                    "Keep event payloads meaningful and stable.",
                    "Do not execute infrastructure side effects from the domain model.",
                    "Add domain tests that assert events are raised for the right state transitions."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the domain events docs to model business facts and keep side effects outside aggregates."),
            ["repositories"] = new(
                "repositories",
                "Access aggregates through repository abstractions with specifications, paging and loading options.",
                "docs/features-domain-repositories.md",
                [
                    "Read the Repository documentation before adding persistence access.",
                    "Keep repository usage outside the domain layer.",
                    "Use specifications for reusable query criteria instead of duplicating predicates.",
                    "Choose loading and paging options deliberately to avoid hidden N+1 behavior.",
                    "Add tests around query semantics or use-case behavior rather than repository plumbing alone."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the repository docs to align aggregate access with specifications and existing persistence conventions."),
            ["specifications"] = new(
                "specifications",
                "Model reusable query and business criteria as composable domain specifications.",
                "docs/features-domain-specifications.md",
                [
                    "Read the Specifications documentation before adding reusable criteria.",
                    "Name specifications after the business criterion they represent.",
                    "Keep specifications composable and side-effect free.",
                    "Use them in repositories or in-memory evaluation where the codebase already supports it.",
                    "Add tests for boundary conditions and composition behavior."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the specifications docs to express reusable criteria before adding repository query logic."),
            ["domain"] = new(
                "domain",
                "Build domain models with aggregates, entities, value objects, typed ids, invariants and policies.",
                "docs/features-domain.md",
                [
                    "Read the Domain documentation before changing core model behavior.",
                    "Identify aggregate boundaries, invariants and value objects before adding services or persistence.",
                    "Keep domain logic independent of application, infrastructure and presentation concerns.",
                    "Use Result or rules for recoverable business failures where the existing pattern does so.",
                    "Add domain tests for invariants, state transitions and emitted domain events."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the domain docs to model invariants first, then implement application and persistence code around them."),
            ["filtering"] = new(
                "filtering",
                "Use DevKit filtering to express complex query filters consistently across application boundaries.",
                "docs/features-filtering.md",
                [
                    "Read the Filtering documentation before adding query filter behavior.",
                    "Locate existing filter models and filter-to-query mapping patterns.",
                    "Keep filter inputs bounded and validate ambiguous or expensive filters.",
                    "Prefer the shared filtering abstraction over ad hoc query parameter parsing.",
                    "Add tests for important filter combinations and empty/default filter behavior."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the filtering docs to align query input models and repository/application query behavior."),
            ["modules"] = new(
                "modules",
                "Structure modular monolith features as independently configurable modules with clear registration.",
                "docs/features-modules.md",
                [
                    "Read the Modules documentation before adding or moving feature registration.",
                    "Place services, endpoints, jobs and handlers in the owning module boundary.",
                    "Keep module dependencies explicit and avoid cross-module service leakage.",
                    "For optional public contracts, call services.AddModuleContracts<ICustomerContract, CustomerContract>(this) in CustomerModule.Register. Inspect IModuleRegistry.Contracts or the Modules dashboard for registered providers and direct consumers.",
                    "Use existing module registration conventions in the host builder.",
                    "Verify the app starts and the selected runtime advertises the expected capabilities."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_capabilities_get"
                ],
                "Use the modules docs to place registrations in the owning module and verify with bdk_project_summary."),
            ["module_communication"] = new(
                "module_communication",
                "Share data between modules in one host through lookups (Pull), notifications, broker messages or queued work (Push).",
                "docs/features-modules.md",
                [
                    "Identify the data owner. Use Pull for current data, Push to announce a committed change, or both when a subscriber needs a fresh lookup.",
                    "Give the owning module a Contracts project with one interface per exposed entity by default. Split interfaces when needed. In Customers.Contracts, group ICustomerContract, the immutable CustomerInfo record, notifications and messages by entity under MyApp.Contracts.Modules.Customers. Keep domain entities, repositories and queries private.",
                    "As a team convention, reference another module's contracts only from the consuming Application layer. Orders.Application and Billing.Application reference Customers.Contracts. Their domain models use customer IDs.",
                    "For Pull, implement ICustomerContract in Customers.Application. Replace individual scoped registrations with AddModuleContracts in CustomerModule.Register and delegate FindAsync and FindManyAsync to internal queries through IRequester.SendAsync to preserve configured behaviors.",
                    "Supply the Contracts and Application markers in that order as generic arguments, two Type arguments or a collection of exactly two types. Inside IModule.Register the owner is implicit. Elsewhere pass the registered module as the final argument.",
                    "Each public IModuleContract interface needs exactly one concrete implementation. Use ILookupContract<Guid, CustomerInfo> and LookupContractBase<Guid, CustomerInfo> for standard lookups or define a narrower interface. Replace a service through normal DI after discovery.",
                    "Prefer NotFoundError for a missing ID. For batches, return one match per distinct known ID in any order and an empty success for no matches. Provider queries implement those conventions.",
                    "Reciprocal reads can use separate public assemblies. Customers.Application may use Orders.Contracts while Orders.Application uses Customers.Contracts. Never call back into the initiating lookup.",
                    "Inject ICustomerContract into Orders handlers. Use Result.Map to convert successful values to local models and preserve failures.",
                    "Choose one Push mechanism for each fact. For a notification, derive CustomerChangedNotification from NotificationBase. Call INotifier.PublishAsync after commit and check the returned IResult. A failed publication cannot undo a committed change. Notifications have no durable delivery guarantee.",
                    "For notifications inside an EF Core Requester-owned transaction use PublishAfterCommitAsync. Propagate scheduling failures. Success means acceptance, rollback discards the snapshot and post-commit failures are logged. There is no immediate fallback.",
                    "Implement NotificationHandlerBase<CustomerChangedNotification> independently in Orders and Billing. Load their Application assemblies before calling AddNotifier().AddHandlers() in the host. ModuleScopeNotificationHandlerBehavior<,> skips disabled subscribers.",
                    "For broker subscriptions, derive CustomerChangedMessage from MessageBase in Customers.Contracts. Implement IMessageHandler<CustomerChangedMessage> in each subscribing Application layer. Configure AddMessaging and one shared IMessageBroker once in the host. Add one WithSubscription per handler to the existing builder.",
                    "Call IMessageBroker.Publish after a successful explicit commit. It returns Task and has no automatic commit hook. WithInProcessBroker waits for processing and has no durable storage. See docs/features-messaging.md for broker behavior.",
                    "For work with one responsible handler, define CustomerLanguageChangedQueueMessage in Customers.Contracts. Configure one shared IQueueBroker through AddQueueing in the host. Subscribe one IQueueMessageHandler<CustomerLanguageChangedQueueMessage> from Billing.Application. Use Notifier or Messaging if Orders and Billing each need a reaction.",
                    "Call IQueueBroker.Enqueue after an explicit commit. A successful enqueue does not confirm that the handler finished. The in-process queue loses pending items on restart. Make repeated processing safe. See docs/features-queueing.md.",
                    "AddModuleContracts discovers public concrete INotification, IMessage and IQueueMessage types as Push contracts. Inspect IModuleRegistry.Contracts or the Modules dashboard for direct constructor consumers, notification handlers and WithSubscription declarations. Handler scanning alone never subscribes a broker consumer. Disabled modules stay visible. Unknown module means attribution was unavailable.",
                    "Use the CustomerInfo snapshot for values at the time of the change. For current values, call FindAsync with the ID and handle a missing customer. An ID alone can identify a deleted customer.",
                    "For the full examples, search for ICustomerContract with bdk_docs_search. Read docs/features-modules.md with bdk_docs_get and follow its next calls to Appendix B."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Identify which module owns the data and when each consumer needs it. Follow Appendix B in Modules to define the contract, then test missing IDs, committed changes and each consumer's reaction.",
                [
                    new("Register both assemblies once inside CustomerModule.Register", """
                        services.AddModuleContracts<ICustomerContract, CustomerContract>(this);
                        """),
                    new("Alternatively, supply both marker types inside CustomerModule.Register", """
                        services.AddModuleContracts([typeof(ICustomerContract), typeof(CustomerContract)]);
                        """),
                    new("Schedule a snapshot inside an EF Core Requester transaction", """
                        var scheduled = await notifier.PublishAfterCommitAsync(
                            new CustomerChangedNotification(snapshot),
                            cancellationToken: cancellationToken);
                        return scheduled.IsSuccess
                            ? Result.Success()
                            : Result.Failure(scheduled.Messages, scheduled.Errors);
                        """),
                    new("Pull the current customer name in Orders through an injected ICustomerContract", """
                        var result = await customers.FindAsync(request.CustomerId, cancellationToken);
                        return result.Map(customer => new OrderCustomer(customer.Id, customer.DisplayName));
                        """),
                    new("Push the CustomerInfo snapshot from Customers after the transaction commits", """
                        var publication = await notifier.PublishAsync(
                            new CustomerChangedNotification(snapshot),
                            cancellationToken: cancellationToken);

                        if (publication.IsFailure)
                        {
                            return Result.Failure(publication.Messages, publication.Errors)
                                .WithMessage("Customer saved, but notification failed.");
                        }

                        return Result.Success();
                        """),
                    new("Use the snapshot in Billing to render an invoice preview", """
                        return previews.RenderAsync(
                            notification.Customer.Id, notification.Customer.PreferredLanguage, cancellationToken);
                        """),
                    new("For broker delivery, declare the message in Customers.Contracts", """
                        public sealed class CustomerChangedMessage(CustomerInfo customer) : MessageBase
                        {
                            public CustomerInfo Customer { get; } = customer;
                        }
                        """),
                    new("Subscribe both consumers on the host's shared broker", """
                        builder.Services.AddMessaging(builder.Configuration)
                            .WithSubscription<CustomerChangedMessage, OrderPreviewMessageHandler>()
                            .WithSubscription<CustomerChangedMessage, InvoicePreviewMessageHandler>()
                            .WithInProcessBroker();
                        """),
                    new("Publish the change in Customers.Application after its explicit commit", """
                        await transaction.CommitAsync(cancellationToken);
                        await broker.Publish(new CustomerChangedMessage(snapshot), cancellationToken);
                        """),
                    new("Handle the message in Orders.Application", """
                        public sealed class OrderPreviewMessageHandler(IOrderPreviews previews)
                            : IMessageHandler<CustomerChangedMessage>
                        {
                            public Task Handle(CustomerChangedMessage message, CancellationToken cancellationToken) =>
                                previews.ShowCustomerNameAsync(
                                    message.Customer.Id, message.Customer.DisplayName, cancellationToken).ThrowIfFailed();
                        }
                        """),
                    new("Define the queue message in Customers.Contracts", """
                        public sealed class CustomerLanguageChangedQueueMessage(Guid customerId, string preferredLanguage)
                            : QueueMessageBase
                        {
                            public Guid CustomerId { get; } = customerId;

                            public string PreferredLanguage { get; } = preferredLanguage;
                        }
                        """),
                    new("Subscribe one Billing handler on the host's queue broker", """
                        builder.Services.AddQueueing(builder.Configuration)
                            .WithSubscription<CustomerLanguageChangedQueueMessage, InvoicePreviewQueueHandler>()
                            .WithInProcessBroker();
                        """),
                    new("Enqueue the committed change in Customers.Application", """
                        await transaction.CommitAsync(cancellationToken);
                        await queueBroker.Enqueue(
                            new CustomerLanguageChangedQueueMessage(snapshot.Id, snapshot.PreferredLanguage),
                            cancellationToken);
                        """),
                    new("Handle queued work in Billing.Application", """
                        public sealed class InvoicePreviewQueueHandler(IInvoicePreviews previews)
                            : IQueueMessageHandler<CustomerLanguageChangedQueueMessage>
                        {
                            public Task Handle(CustomerLanguageChangedQueueMessage message, CancellationToken cancellationToken) =>
                                previews.RenderAsync(
                                    message.CustomerId, message.PreferredLanguage, cancellationToken).ThrowIfFailed();
                        }
                        """)
                ]),
            ["requester_notifier"] = new(
                "requester_notifier",
                "Dispatch application requests and notifications through requester/notifier pipelines.",
                "docs/features-requester-notifier.md",
                [
                    "Read the Requester and Notifier documentation before adding dispatch behavior.",
                    "Use requester for request/response use cases and notifier for fan-out notifications.",
                    "Use PublishAsync for immediate publication after your commit. PublishAfterCommitAsync accepts work only in a supported EF Core Requester transaction. Check the scheduling result. Caller cancellation applies through commit, then host shutdown governs publication. Rollback discards pending items and publication failures are logged.",
                    "Keep pipeline behaviors focused on cross-cutting concerns.",
                    "Avoid service locator patterns in handlers; depend on explicit abstractions.",
                    "Add tests for handler behavior and pipeline effects that change outcomes."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the requester/notifier docs to choose request or notification dispatch and handler registration."),
            ["results"] = new(
                "results",
                "Represent success, failure, validation messages and recoverable errors explicitly with Result types.",
                "docs/features-results.md",
                [
                    "Read the Results documentation before changing error handling.",
                    "Use Result for expected business or validation failures.",
                    "Reserve exceptions for exceptional infrastructure or programming failures.",
                    "Propagate messages and errors without losing useful context.",
                    "Add tests for both success and failure outcomes."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the results docs to model recoverable failures explicitly before adding handler or domain logic."),
            ["rules"] = new(
                "rules",
                "Express reusable business rules as composable validations with consistent Result outcomes.",
                "docs/features-rules.md",
                [
                    "Read the Rules documentation before adding validation logic.",
                    "Put invariant rules close to the domain concept they protect.",
                    "Keep rules focused, named and independently testable.",
                    "Compose rules instead of duplicating validation logic across handlers.",
                    "Add tests for pass, fail and edge conditions."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the rules docs to express business checks as reusable rule objects with Result outcomes."),
            ["startuptasks"] = new(
                "startuptasks",
                "Run application startup work through structured, observable and dependency-aware startup tasks.",
                "docs/features-startuptasks.md",
                [
                    "Read the StartupTasks documentation before adding startup work.",
                    "Use startup tasks for bounded initialization, not long-running background loops.",
                    "Make ordering and dependencies explicit where needed.",
                    "Keep startup work idempotent so restarts are safe.",
                    "Verify startup behavior with logs and focused tests around task registration or execution."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_logs_query",
                    "bdk_errors_recent"
                ],
                "Use the startup tasks docs to add idempotent initialization and verify startup logs."),
            ["document_storage"] = new(
                "document_storage",
                "Store and query JSON-like documents through the provider-agnostic DocumentStorage abstraction.",
                "docs/features-storage-documents.md",
                [
                    "Read the DocumentStorage documentation before adding document persistence.",
                    "Choose document ids, partitions and query shape deliberately.",
                    "Keep document contracts version-tolerant and serialization-safe.",
                    "Use the application storage abstraction instead of provider-specific APIs in application code.",
                    "Add tests for save, load, query and missing-document behavior."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the document storage docs to align document contracts and provider-independent access."),
            ["blob_storage"] = new(
                "blob_storage",
                "Store binary content through Result-native, stream-first, provider-neutral Blob Storage clients.",
                "docs/features-storage-blobs.md",
                [
                    "Read the Blob Storage documentation before adding blob operations.",
                    "Resolve named blob clients through IBlobStoreClientFactory instead of depending on provider implementations.",
                    "Keep uploads and downloads stream-first; do not dispose caller-provided upload streams.",
                    "Use ContentType and ContentTypeExtensions for content type handling, and use sha256-prefixed expected hashes when integrity is required.",
                    "Use prefix queries for listing, require explicit full-scan approval, and keep list/properties/exists operations content-free.",
                    "Use UploadFileAsync, DownloadToFileAsync or SaveToFileAsync when moving content between blobs and configured file providers.",
                    "Add tests for success, missing blob, conflict, size-limit, integrity, listing and stream ownership behavior."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_api_search",
                    "bdk_project_summary",
                    "bdk_blobs_summary",
                    "bdk_blobs_clients"
                ],
                "Use the blob storage docs to keep binary content access provider-neutral, stream-first and Result-native."),
            ["file_storage"] = new(
                "file_storage",
                "Read, write, move and monitor files through extensible FileStorage providers and behaviors.",
                "docs/features-storage-files.md",
                [
                    "Read the FileStorage documentation before adding file operations.",
                    "Keep application code provider-agnostic and use configured storage abstractions.",
                    "Validate paths, names and content boundaries carefully.",
                    "Model overwrite, missing-file and concurrency behavior explicitly.",
                    "Add tests for success, missing file and failure paths."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use the file storage docs to keep file operations provider-independent and test edge cases."),
            ["monitoring"] = new(
                "monitoring",
                "Detect storage changes and process file events through configurable monitoring pipelines.",
                "docs/features-storage-monitoring.md",
                [
                    "Read the Storage Monitoring documentation before adding watchers or event processors.",
                    "Choose watched locations, filters and polling/event behavior deliberately.",
                    "Keep event processing idempotent because file systems can emit duplicate or reordered events.",
                    "Use logs and runtime diagnostics to verify monitoring behavior.",
                    "Add tests around event handling logic and configuration shape where practical."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_logs_query",
                    "bdk_errors_recent"
                ],
                "Use the storage monitoring docs to configure watchers and verify file event processing through logs."),
            ["dashboard"] = new(
                "dashboard",
                "Add developer dashboard pages with server-rendered RazorSlice content and dashboard navigation metadata.",
                "docs/features-presentation-dashboard.md",
                [
                    "Read the Dashboard documentation before adding a page.",
                    "Use the built-in Modules page (key modules) at {groupPath}/modules and /modules/contracts to inspect providers, registered direct consumers and disabled subscribers. These views show registration metadata, with no runtime call counts.",
                    "Choose whether the page belongs to a DevKit package or a project module.",
                    "Use a dashboard page provider or page set matching existing project conventions.",
                    "Keep page data bounded and read through in-process services, not ad hoc HTTP calls.",
                    "Verify the page is visible only when the owning feature is enabled."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary",
                    "bdk_capabilities_get"
                ],
                "Use docs to add the dashboard page, then verify the dashboard and MCP summary expose the expected feature."),
            ["project_dashboard_page"] = new(
                "project_dashboard_page",
                "Add a project-owned dashboard page for module-specific local diagnostics.",
                "docs/features-presentation-dashboard.md",
                [
                    "Read the Dashboard documentation before adding project UI.",
                    "Place the page in the owning presentation module.",
                    "Prefer a module dashboard page set when the module owns multiple pages.",
                    "Use module/application services for bounded read models.",
                    "Add tests for page provider metadata and content model behavior when practical."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_project_summary"
                ],
                "Use docs to follow dashboard conventions and keep the page scoped to project diagnostics."),
            ["project_mcp_tools"] = new(
                "project_mcp_tools",
                "Add project-owned MCP operations to the DevKit bdk mcp server through app-side IMcpHandler implementations, without changing the CLI tool catalog.",
                "docs/features-cli-mcp.md",
                [
                    "Read the Project-owned operations section of the MCP documentation (bdk_docs_get with source docs/features-cli-mcp.md). Project tools are not new bdk_* tools and are not dynamic MCP tools: the CLI catalog stays stable and agents reach them through bdk_project_operations and bdk_project_call.",
                    "Confirm a project-owned operation fits. Use it for bounded local-development inspection, validation, explanation, investigation or controlled workflows owned by one application or module. Do not mirror the normal application API (no CRUD) and do not add a stable bdk_* tool; that is reserved for DevKit-owned features.",
                    "Implement IMcpHandler in the presentation layer of the owning module. Inject existing application services such as IRequester instead of touching databases or HTTP endpoints. The handler runs inside the application process, and the contracts (IMcpHandler, McpCapability, McpRequest, McpResponse, McpArgumentReader) need no MCP SDK package.",
                    "Choose client-safe operation names: lowercase letters, digits, underscores or hyphens only, prefixed by the project or module (for example commerce_inspect_customer). Do not use the reserved bdk_ prefix, dots or camelCase; bdk_project_call rejects such names and MCP clients cache them.",
                    "Advertise each operation as a McpCapability(name, toolset, \"project\", description) with Owner, Category and an ArgumentSchema (type object, additionalProperties false, described properties) so agents and the dashboard can discover the arguments. Pick the least powerful toolset: diagnostics for read-only, operations for controlled actions, admin for destructive work that also requires explicit confirm arguments inside arguments.",
                    "In HandleAsync match request.Operation and return McpResponse.Unavailable(McpErrorCode.FeatureUnavailable, ...) for unknown operations. Read and validate arguments with McpArgumentReader and return McpErrorCode.OperationFailed for missing or invalid input. Return McpResponse.Success with a short summary and compact structured data.",
                    "Keep results bounded and agent-oriented: enforce limits, set truncated when data is cut, add hints or next calls, and never return secrets, HTML, Razor models or unbounded payloads.",
                    "Register handlers on the host builder: DevKitWebApplication.CreateBuilder(args)...AddMcp(mcp => mcp.WithHandler<THandler>()) or WithHandlersFromAssembly<TModuleMarker>() when a module owns several. Registration follows the host's local MCP decision, so handlers are development-only; use Enabled(true) or Enabled(false) only for a deliberate override. Alternatively services.AddMcpHandler<THandler>() works in explicit registrations.",
                    "Add unit tests for capability metadata (name, toolset, feature project, owner, schema), unknown-operation handling, argument validation and the success data shape using fakes or substitutes for the injected services.",
                    "Run the app in Development and verify with bdk_project_summary, bdk_project_operations and bdk_project_call (operation, toolset and arguments). Start bdk mcp with --toolset diagnostics,operations (or admin) when the operation needs more than diagnostics. The dashboard MCP page lists handlers, operations and argument schemas."
                ],
                [
                    "bdk_docs_search",
                    "bdk_docs_get",
                    "bdk_api_search",
                    "bdk_project_summary",
                    "bdk_capabilities_get",
                    "bdk_project_operations",
                    "bdk_project_call"
                ],
                "Read the project-owned operations docs, confirm the operation is bounded local-development tooling, implement an IMcpHandler with a client-safe operation name, capability and argument schema in the owning module, register it with AddMcp, add focused tests, then verify with bdk_project_operations and bdk_project_call while the app runs.",
                [
                    new("Project-owned handler with a capability, argument schema and bounded result", """
                        public sealed class CommerceMcpHandler(IRequester requester) : IMcpHandler
                        {
                            private const string InspectCustomerOperation = "commerce_inspect_customer";

                            public IReadOnlyCollection<McpCapability> Capabilities { get; } =
                            [
                                new(InspectCustomerOperation, McpToolset.Diagnostics, "project", "Inspects customer profile and recent order state.")
                                {
                                    Owner = "commerce",
                                    Category = "customers",
                                    ArgumentSchema = new
                                    {
                                        type = "object",
                                        additionalProperties = false,
                                        required = new[] { "customerNumber" },
                                        properties = new
                                        {
                                            customerNumber = new { type = "string", description = "Customer number to inspect." }
                                        }
                                    }
                                }
                            ];

                            public async ValueTask<McpResponse> HandleAsync(McpRequest request, CancellationToken cancellationToken)
                            {
                                if (!string.Equals(request.Operation, InspectCustomerOperation, StringComparison.Ordinal))
                                {
                                    return McpResponse.Unavailable(
                                        McpErrorCode.FeatureUnavailable,
                                        $"Operation '{request.Operation}' is not supported.");
                                }

                                var customerNumber = McpArgumentReader.GetString(request.Arguments, "customerNumber");
                                if (string.IsNullOrWhiteSpace(customerNumber))
                                {
                                    return McpResponse.Unavailable(McpErrorCode.OperationFailed, "customerNumber is required.");
                                }

                                // Query an existing application use case; return a bounded read model, not entities.
                                var result = await requester.SendAsync(new CustomerSummaryQuery(customerNumber), cancellationToken: cancellationToken);

                                return result.IsSuccess
                                    ? McpResponse.Success($"Inspected customer '{customerNumber}'.", new { customerNumber, summary = result.Value })
                                    : McpResponse.Failure(McpErrorCode.OperationFailed, $"Customer '{customerNumber}' could not be inspected.");
                            }
                        }
                        """),
                    new("Register project handlers on the DevKit web host builder", """
                        var builder = DevKitWebApplication.CreateBuilder(args)
                            .AddConfiguration()
                            .AddLogging()
                            .AddModules(modules => modules
                                .WithModule<CommerceModule>())
                            .AddMcp(mcp => mcp
                                .WithHandler<CommerceMcpHandler>());

                        // Or register every IMcpHandler in the module assembly:
                        // .AddMcp(mcp => mcp.WithHandlersFromAssembly<CommerceModule>());
                        """),
                    new("Discover and call the operation through the stable bdk tools", """
                        { "name": "bdk_project_operations", "arguments": {} }

                        {
                          "name": "bdk_project_call",
                          "arguments": {
                            "operation": "commerce_inspect_customer",
                            "toolset": "diagnostics",
                            "arguments": { "customerNumber": "CUST-10042" }
                          }
                        }
                        """)
                ])
        };

    private static readonly IReadOnlyList<GuidanceTopicAlias> TopicAliases =
    [
        new("jobs", ["job", "jobs", "background job", "scheduled job", "recurring job"]),
        new("messaging", ["message", "messages", "messaging", "broker", "publisher", "subscriber", "subscription"]),
        new("queueing", ["queue", "queues", "queued", "queueing", "queue message", "queue processor", "IQueueMessage", "IQueueBroker", "AddQueueing"]),
        new("orchestration", ["orchestration", "orchestrations", "orchestrator", "workflow", "signal", "timer"]),
        new("pipelines", ["pipeline", "pipelines", "step", "steps"]),
        new("profiling", ["profiling", "operation profiling", "request profiling", "operation recording", "record operations", "recordings", "segment", "segments", "ioperationprofiler", "runsegmentasync", "beginsegment", "joinorstartasync"]),
        new("caching", ["cache", "caching", "memory cache"]),
        new("mapping", ["map", "maps", "mapping", "mapper", "mapster", "dto conversion"]),
        new("serialization", ["serialization", "serializer", "serializing", "json", "payload"]),
        new("utilities", ["utility", "utilities", "helper", "helpers", "time provider", "clock", "ids", "hashing", "cloning"]),
        new("commands_queries", ["command", "commands", "query", "queries", "handler", "handlers", "cqrs", "use case", "request handler"]),
        new("application_events", ["application event", "application events", "notification event"]),
        new("activeentity", ["activeentity", "active entity", "active record"]),
        new("domain_events", ["domain event", "domain events"]),
        new("repositories", ["repository", "repositories", "repo"]),
        new("specifications", ["specification", "specifications", "criteria", "predicate"]),
        new("domain", ["domain", "aggregate", "aggregates", "entity", "entities", "value object", "value objects", "typed id", "invariant", "ddd"]),
        new("filtering", ["filter", "filters", "filtering"]),
        new("modules", ["module", "modules", "modular"]),
        new("module_communication", [
            "module communication", "communication between modules", "communication across modules", "modules communicate", "module contract", "module contracts",
            "share data between modules", "share data across modules", "modules share data", "data from another module", "cross-module notifications", "notifications between modules",
            "messages between modules", "cross-module messages", "module message", "module messages", "change messages",
            "queue between modules", "queue work between modules", "queued work between modules", "queue messages between modules", "cross-module queue", "module queue",
            "AddModuleContracts", "IModuleContract", "ILookupContract", "reciprocal reads", "reciprocal module dependencies",
            "contract consumers", "register contracts", "module dependencies", "modules dashboard", "modules page"
        ]),
        new("requester_notifier", ["requester", "notifier", "mediator", "request pipeline", "notification pipeline", "PublishAfterCommitAsync", "publish after commit", "deferred publication"]),
        new("results", ["result", "results", "error handling", "recoverable failure"]),
        new("rules", ["rule", "rules", "business rule", "business rules", "validation"]),
        new("startuptasks", ["startup task", "startup tasks", "startuptask", "initialization", "startup work"]),
        new("document_storage", ["document storage", "documentstore", "document store", "documents"]),
        new("blob_storage", ["blob storage", "blobstore", "blob store", "blobs", "binary storage", "binary content"]),
        new("file_storage", ["file storage", "filestorage", "file store", "files"]),
        new("monitoring", ["monitoring", "storage monitoring", "file monitoring", "watcher", "watchers", "file watcher"]),
        new("project_mcp_tools", ["project mcp", "project mcp tool", "project mcp tools", "project mcp operation", "project mcp operations", "project owned operation", "project owned operations", "project operation", "project operations", "project specific mcp", "custom mcp tool", "custom mcp tools", "custom mcp operation", "mcp handler", "mcp handlers", "imcphandler", "mcpcapability", "bdk project call", "bdk project operations"]),
        new("project_dashboard_page", ["project dashboard", "project dashboard page", "module dashboard"]),
        new("dashboard", ["dashboard", "dashboard page", "razor dashboard", "developer dashboard", "modules page"])
    ];

    private static readonly ISet<string> ApiReferenceTopics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "results",
        "rules",
        "repositories",
        "specifications",
        "domain",
        "domain_events",
        "requester_notifier",
        "commands_queries",
        "application_events",
        "jobs",
        "queueing",
        "messaging",
        "orchestration",
        "document_storage",
        "blob_storage",
        "file_storage",
        "monitoring",
        "caching",
        "profiling"
    };

    /// <summary>
    /// Lists available guidance topics.
    /// </summary>
    /// <param name="arguments">The ignored tool arguments.</param>
    /// <returns>The response.</returns>
    public McpResponse List(JsonElement arguments)
        => McpResponse.Success(
            $"Found {Topics.Count} DevKit guidance topic(s).",
            new
            {
                topics = Topics.Values
                    .OrderBy(topic => topic.Topic, StringComparer.OrdinalIgnoreCase)
                    .Select(topic => new
                    {
                        topic = topic.Topic,
                        summary = topic.Summary,
                        docs = topic.Docs
                    })
                    .ToArray()
            });

    /// <summary>
    /// Gets guidance for a topic.
    /// </summary>
    /// <param name="arguments">The tool arguments.</param>
    /// <returns>The response.</returns>
    public McpResponse Get(JsonElement arguments)
    {
        var topic = McpJson.GetString(arguments, "topic")?.Trim();
        var query = McpJson.GetString(arguments, "query")?.Trim();
        if (!string.IsNullOrWhiteSpace(topic))
        {
            if (!Topics.TryGetValue(topic, out var guidance))
            {
                return McpResponse.Unavailable(
                    McpErrorCode.FeatureUnavailable,
                    $"Guidance topic '{topic}' is not available.",
                    "Call bdk_guidance_list to inspect available guidance topics, or call bdk_guidance_get with a natural-language query.",
                    [
                        new McpNextCall("bdk_guidance_list", new { }),
                        new McpNextCall("bdk_guidance_get", new { query = topic })
                    ]);
            }

            return CreateGuidanceResponse([guidance], query);
        }

        var inferredGuidance = InferTopics(query);
        if (inferredGuidance.Count > 0)
        {
            return CreateGuidanceResponse(inferredGuidance, query);
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return this.List(arguments);
        }

        return McpResponse.Unavailable(
            McpErrorCode.FeatureUnavailable,
            "No matching DevKit guidance topic could be inferred.",
            "Call bdk_guidance_list to inspect available topics, or retry bdk_guidance_get with a query that mentions a DevKit feature area such as jobs, repositories, specifications, storage, modules, rules or dashboard work.",
            [
                new McpNextCall("bdk_guidance_list", new { }),
                new McpNextCall("bdk_guidance_get", new { query })
            ]);
    }

    private static McpResponse CreateGuidanceResponse(IReadOnlyList<GuidanceTopic> guidanceTopics, string query)
    {
        if (guidanceTopics.Count == 0)
        {
            return McpResponse.Unavailable(
                McpErrorCode.OperationFailed,
                "No guidance topic was selected.",
                "Call bdk_guidance_list to inspect available guidance topics.",
                [new McpNextCall("bdk_guidance_list", new { })]);
        }

        if (guidanceTopics.Count == 1)
        {
            var guidance = guidanceTopics[0];
            return McpResponse.Success(
                $"Returned DevKit guidance for {guidance.Topic}.",
                new
                {
                    guidance.Topic,
                    guidance.Summary,
                    guidance.Docs,
                    query,
                    steps = guidance.Steps,
                    examples = guidance.Examples ?? [],
                    recommendedTools = GetRecommendedTools(guidance),
                    prompt = guidance.Prompt,
                    workflow = GetWorkflow(guidance)
                },
                next: GetNextCalls(guidance));
        }

        return McpResponse.Success(
            $"Returned DevKit guidance for {string.Join(", ", guidanceTopics.Select(guidance => guidance.Topic))}.",
            new
            {
                query,
                topics = guidanceTopics.Select(guidance => new
                {
                    guidance.Topic,
                    guidance.Summary,
                    guidance.Docs,
                    steps = guidance.Steps,
                    examples = guidance.Examples ?? [],
                    recommendedTools = GetRecommendedTools(guidance),
                    prompt = guidance.Prompt
                }).ToArray(),
                workflow = guidanceTopics.Any(UsesApiReference)
                    ? new[] { "guidance", "docs", "api reference", "code", "runtime verification" }
                    : new[] { "guidance", "docs", "code", "runtime verification" }
            },
            next:
            guidanceTopics
                .SelectMany(GetNextCalls)
                .Append(new McpNextCall("bdk_project_summary", new { }))
                .DistinctBy(call => call.Tool + JsonSerializer.Serialize(call.Arguments, CliJson.Options))
                .ToArray());
    }

    private static IReadOnlyList<string> GetRecommendedTools(GuidanceTopic guidance)
        => UsesApiReference(guidance) && !guidance.RecommendedTools.Contains("bdk_api_search", StringComparer.OrdinalIgnoreCase)
            ? guidance.RecommendedTools.Concat(["bdk_api_search"]).ToArray()
            : guidance.RecommendedTools;

    private static IReadOnlyList<string> GetWorkflow(GuidanceTopic guidance)
        => UsesApiReference(guidance)
            ? ["guidance", "docs", "api reference", "code", "runtime verification"]
            : ["guidance", "docs", "code", "runtime verification"];

    private static IReadOnlyList<McpNextCall> GetNextCalls(GuidanceTopic guidance)
    {
        var calls = new List<McpNextCall>
        {
            new("bdk_docs_search", new { query = guidance.Topic }),
            new("bdk_docs_get", new { source = guidance.Docs })
        };

        if (UsesApiReference(guidance))
        {
            calls.Add(new McpNextCall("bdk_api_search", guidance.Topic == "profiling"
                ? new { query = "IOperationProfiler" }
                : (object)new { query = guidance.Topic, topic = guidance.Topic }));
        }

        calls.Add(new McpNextCall("bdk_project_summary", new { }));

        return calls;
    }

    private static bool UsesApiReference(GuidanceTopic guidance)
        => ApiReferenceTopics.Contains(guidance.Topic);

    private static IReadOnlyList<GuidanceTopic> InferTopics(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        if (Topics.TryGetValue(query.Trim(), out var exactGuidance))
        {
            return [exactGuidance];
        }

        var normalizedQuery = Normalize(query);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<GuidanceTopic>();

        foreach (var alias in TopicAliases)
        {
            if (alias.Terms.Any(term => ContainsTerm(normalizedQuery, term)) &&
                seen.Add(alias.Topic) &&
                Topics.TryGetValue(alias.Topic, out var guidance))
            {
                result.Add(guidance);
            }
        }

        return result;
    }

    private static bool ContainsTerm(string normalizedQuery, string term)
        => normalizedQuery.Contains($" {Normalize(term).Trim()} ", StringComparison.Ordinal);

    private static string Normalize(string value)
    {
        var characters = value.ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : ' ')
            .ToArray();

        return $" {new string(characters)} ";
    }

    private sealed record GuidanceTopic(
        string Topic,
        string Summary,
        string Docs,
        IReadOnlyList<string> Steps,
        IReadOnlyList<string> RecommendedTools,
        string Prompt,
        IReadOnlyList<GuidanceExample> Examples = null);

    private sealed record GuidanceExample(string Title, string Code)
    {
        public string Language => "csharp";
    }

    private sealed record GuidanceTopicAlias(string Topic, IReadOnlyList<string> Terms);
}
