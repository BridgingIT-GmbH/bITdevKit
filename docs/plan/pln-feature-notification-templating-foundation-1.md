---
goal: Prepare Notifications for templated email without a template engine
version: 1.1
date_created: 2026-12-04
last_updated: 2026-12-04
status: Completed
tags: [feature, notifications, templating]
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-brightgreen)

Implement the first Notifications slice. Ordinary email goes through a supplied-content strategy. A typed resolver selects that strategy or an optional template strategy. A dummy strategy in the test project proves that a template request reaches the selected strategy and that the outbox stores the resulting email. Execute this plan for the engine-free implementation. Use the [notification templating design](pln-feature-notification-templating-1.md) for the later adapter.

## 1. Requirements & Constraints

- **REQ-001** Add nullable `EmailMessage.Culture`. Accept an optional culture override on the template request. On the template path, normalize the selected explicit culture and apply this precedence: request override, message culture, strategy default.
- **REQ-002** Add a typed template request carrying a logical template name, a model, an optional culture override, and email's `IncludeHtml` flag. Keep the existing message ID, attachments, delivery window, and cancellation contracts.
- **REQ-003** Resolve content strategies for the exact notification message type. Email selects a template strategy only when a template is requested and the email builder enabled an available strategy. Ordinary email and templated email without an available strategy use the supplied-content strategy. Missing or invalid supplied content fails through existing email validation.
- **REQ-004** Fingerprint the submitted request before resolving a strategy. A matching request with the same ID returns the existing receipt. A different request with the same ID returns `ConflictError`. Preserve existing fingerprints for ordinary emails with no culture and for other existing message types.
- **REQ-005** Store the prepared email and its attachments through the existing outbox path. Scheduled delivery and retries send the stored email. The template model stays in admission and outside the delivery payload.
- **REQ-006** The email template strategy receives template inputs and returns only subject, plain-text body, and optional HTML. The email adapter applies those fields to the detached email. Preserve the submitted ID, sender, recipients, headers, priority, attachments, and inline resources. Existing email preparation still applies configured defaults.
- **REQ-007** Rendered email requires a nonblank subject and plain-text body, plus a nonblank HTML body when `IncludeHtml` is true. A missing part returns a failed result with a safe error before commit. Ordinary and supplied-content fallback email retain existing SMTP validation.
- **REQ-008** Snapshot the concrete `EmailTemplateRequest<TModel>` once and use that snapshot for the fingerprint and strategy. Compare the model's exact serialized bytes inside a distinct templated-request fingerprint. Preserve the ordinary submission algorithm, including its JSON property sorting.
- **REQ-009** Keep templated admission generic over the message and concrete request types. Email owns culture precedence, `IncludeHtml`, and rendered-content validation. A future channel can add its own submission API, request fields, and strategy without changing the shared fingerprint, outbox, or worker.
- **CON-001** Keep the dummy strategy in the test assembly and register it explicitly in the test host. The production implementation uses the built-in supplied-content strategy and may use a host-provided template strategy.
- **CON-002** Use the current Notifications dependencies, outbox schema, SMTP transport, and worker. Defer template lookup, suffixes, culture fallback, and renderer integration to Templating.

## 2. Implementation Steps

### Implementation Phase 1

- **GOAL-001** Direct email and the no-renderer fallback commit through the same admission flow and use the same supplied-content strategy. Both APIs resolve in the same service scope and persist the existing email payload shape, with only the optional `Culture` field added.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-001 | In `src/Application.Notifications/EmailNotificationMessage.cs`, add nullable `Culture` and omit it when null during serialization. In `src/Application.Notifications/Templating/`, add `NotificationTemplateRequest<TModel>` with `TemplateName`, `Model`, and `CultureOverride = null`. Derive `EmailTemplateRequest<TModel>` and add `IncludeHtml = false`. Add `ITemplatedEmailService.QueueAsync<TModel>(EmailMessage, EmailTemplateRequest<TModel>, NotificationQueueOptions, CancellationToken)` returning `Task<Result<NotificationReceipt>>`. Add an extension overload that omits queue options. | ✅ | 2026-12-04 |
| TASK-002 | In `src/Application.Notifications/Templating/`, add `INotificationContentStrategy<TMessage>.PrepareAsync<TModel>` returning `Task<Result<TMessage>>` and a synchronous `INotificationContentStrategyResolver<TMessage>.Resolve<TModel>` returning `Result<INotificationContentStrategy<TMessage>>`. Resolvers choose among explicitly injected strategies and can reject unsupported requests before preparation. Implement `DefaultEmailContentStrategy` to return the detached email as supplied. Implement `EmailContentStrategyResolver` to select `TemplatedEmailContentStrategy` only when there is a concrete email template request and an enabled template strategy. Otherwise select the supplied-content strategy. Depends on TASK-001. | ✅ | 2026-12-04 |
| TASK-003 | In `src/Application.Notifications/Templating/`, define `IEmailTemplateContentStrategy.RenderAsync<TModel>(EmailTemplateRequest<TModel>, string? culture, CancellationToken)` returning `Task<Result<EmailTemplateContent>>`. Define `EmailTemplateContent` with `Subject`, `TextBody`, and nullable `HtmlBody`. In `TemplatedEmailContentStrategy.PrepareAsync`, pass only the concrete template request and selected culture to the strategy. Propagate a failed result. Return `ValidationError` naming a missing required field when the subject or text is blank, or HTML is blank when requested. On success, assign only `Subject`, `TextBody`, and `HtmlBody` to the detached email. Set `HtmlBody` to null when `IncludeHtml` is false. Depends on TASK-001 and TASK-002. | ✅ | 2026-12-04 |
| TASK-004 | In `src/Application.Notifications/NotificationService.cs`, share admission for ordinary and templated submissions. Accept the concrete request type alongside `TMessage` and `TModel`. Inside the existing cancellation and error handling, serialize the request once and deserialize the detached request as its concrete type. Require a nonblank template name and a model whose runtime type survives JSON serialization. Keep selection of the explicit culture in the email submission path. Normalize it with `CultureInfo.GetCultureInfo(value).Name`, returning a validation failure for an invalid value and passing null when both culture inputs are absent. Capture the model JSON token's original UTF-8 bytes for TASK-005. Retain the detached concrete request when passing it through the base request contract. Depends on TASK-001. | ✅ | 2026-12-04 |
| TASK-005 | In `src/Application.Notifications/NotificationService.cs`, add a templated fingerprint using a JSON object with `kind: "template-v1"`, the original message snapshot, the concrete request's serialized fields other than the model, normalized explicit culture, and the model bytes encoded as a Base64 string. Include every concrete request field, including email's HTML flag, without making the common helper depend on the email request. Feed the object and normalized delivery window to the existing SHA-256 fingerprint helper. Keep the ordinary submission input and hash unchanged. Use the same templated submission hash for the initial replay check, the existing protected fingerprint when encryption is enabled, and the concurrent-writer replay check. For a matching request, return the existing receipt before resolving content. Otherwise invoke the resolver and its strategy for the exact `TMessage` when registered, then run existing preparation, validation, binary extraction, encryption, commit, and wake-up. Depends on TASK-002 through TASK-004. | ✅ | 2026-12-04 |
| TASK-006 | In `src/Application.Notifications/Builder/NotificationRegistrationExtensions.cs`, have `AddEmail` register the scoped templated API and ordinary service through the same admission implementation. Register the built-in resolver and supplied-content strategy. In `SmtpNotificationBuilder`, use `WithTemplating()` for the default registered email template strategy and `WithTemplating<TStrategy>()` for an explicit scoped implementation. Apply the selection after SMTP configuration validation. Omitting `WithTemplating` disables the template strategy, and an absent default leaves supplied content available. In `SmtpNotificationBuilder` and `src/Application.Notifications/NotificationTypeOptions.cs`, add `WithContentResolver<TResolver>()` constrained to the configured message type's resolver. An explicit resolver overrides the built-in resolver in either builder call order. Depends on TASK-001 through TASK-005. | ✅ | 2026-12-04 |

### Implementation Phase 2

- **GOAL-002** An explicitly registered dummy prepares templated email through the public submission API. The focused Notifications tests verify strategy selection, storage, and replay.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-007 | In `tests/Application.UnitTests/Notifications/NotificationTemplatingTests.cs`, add a test-only `DummyEmailTemplateStrategy`. Register it with `AddEmail(email => email.WithFakeSmtpClient().WithTemplating<DummyEmailTemplateStrategy>())`. For template `reservation-confirmation` and a test model containing a reservation reference, return deterministic `EmailTemplateContent` with a subject and plain-text body containing the template name, effective culture, and reference. Use `en-US` as the dummy default. Populate HTML only when `IncludeHtml` is true. Record invocations to verify resolver selection and that replay skips preparation. Use the existing Notifications test host and in-memory outbox patterns. Depends on Phase 1. | ✅ | 2026-12-04 |
| TASK-008 | In `tests/Application.UnitTests/Notifications/NotificationTemplatingTests.cs`, add the cases in section 6 and run the focused Notifications test command. Depends on TASK-007. | ✅ | 2026-12-04 |
| TASK-009 | In `docs/features-notifications.md`, document fluent configuration and templated submission using a fictional reservation, supplied fallback content, and optional culture. Describe the content-only strategy contract and host registration. Keep the test dummy out of the setup example. Depends on Phase 1. | ✅ | 2026-12-04 |

## 3. Alternatives

- **ALT-001** Ship a dummy renderer in the runtime package. An explicitly registered test fixture proves the integration path and leaves production hosts free to supply their own strategy.
- **ALT-002** Render inside the SMTP transport. Admission-time preparation commits the final content once and preserves it across retries and template changes.

## 4. Dependencies

- **DEP-001** Existing Notifications serializer, scoped services, result types, in-memory outbox, and SMTP test support.
- **DEP-002** The later DevKit adapter will use Templating's culture-aware lookup. The integration contract for that lookup is deferred.

## 5. Files

- **FILE-001** `src/Application.Notifications/Templating/` for the request, service, resolver, and strategies.
- **FILE-002** `src/Application.Notifications/EmailNotificationMessage.cs`, `NotificationService.cs`, `NotificationTypeOptions.cs`, and `Builder/NotificationRegistrationExtensions.cs` for the culture property, shared admission, and fluent registration.
- **FILE-003** `tests/Application.UnitTests/Notifications/NotificationTemplatingTests.cs` for the dummy and behavior checks.
- **FILE-004** `docs/features-notifications.md` for usage.

## 6. Testing

- **TEST-001** Ordinary email uses the supplied-content strategy even with the dummy registered. A template request without the dummy queues supplied content or returns the normal validation failure when the fallback body is missing.
- **TEST-002** The dummy receives the logical name, typed model, and selected culture. Cover request override, message culture, omitted culture, invalid culture, and both values of `IncludeHtml`.
- **TEST-003** The stored email contains the prepared subject and bodies and retains the submitted ID, sender, recipients, headers, priority, attachments, and inline resources. Missing rendered subject or text, missing requested HTML, a strategy failure, or cancellation during preparation produces no committed row.
- **TEST-004** Submit a templated request with a stable ID and verify replay returns the original receipt without another strategy invocation. Under that same ID, change only `IncludeHtml` and verify a conflict. Reorder the entries in a model dictionary without changing any values and verify a conflict. Repeat the ordinary email case with headers inserted in a different order and verify the existing receipt is returned.
- **TEST-005** Register an email override with `AddEmail(email => email.WithTemplating().WithContentResolver<AppEmailContentResolver>())` and a test print resolver with `AddTransport<PrintMessage, PrintTransport>("print", configure: print => print.WithContentResolver<PrintContentResolver>())`. Verify that each message uses only its selected resolver, reversing the email builder calls preserves its resolver selection, and a type without a resolver accepts ordinary submissions and rejects new template requests.
- **TEST-006** Run `dotnet test tests/Application.UnitTests/Application.UnitTests.csproj --filter FullyQualifiedName~Notifications` from the repository root.
- **TEST-007** Verify that `WithTemplating()` uses the registered default strategy for a template request, and uses supplied content when no default is registered. Verify that `WithTemplating<TStrategy>()` selects its explicit implementation even when a default is registered. Verify that a registered default is unused when the email builder omits `WithTemplating`.
- **TEST-008** For one matching templated replay with content protection enabled, assert the protected fingerprint is used and the strategy is skipped. Confirm that the stored delivery payload can be read as `EmailMessage` and contains no template model.
- **TEST-009** Exercise shared templated admission with a test-only print request, model, and strategy. Verify that a print-specific request field reaches the strategy, changing that field under the same ID conflicts, and the resulting print payload enters the same outbox. Keep the print submission API and renderer test-only.

The Notifications filter passed 66 tests. The full Application unit test project passed 2,562 tests.

## 7. Risks & Assumptions

- **RISK-001** Request properties that affect strategy output must be included in the fingerprint. Compare model bytes as emitted by the existing serializer and keep one model contract per logical template name.
- **RISK-002** Concurrent first submissions can both prepare content. Keep preparation free of external side effects. Existing outbox arbitration determines the stored snapshot.
- **ASSUMPTION-001** The test dummy demonstrates the contract through real admission. Future message types can register their own strategies through the same typed extension point.

## 8. Related Specifications / Further Reading

- [Notification templating design](pln-feature-notification-templating-1.md)
- [Notifications specification](../specs/spec-application-notifications.md)
- [Application Templating specification](../specs/spec-application-templating.md)
- [Notifications guide](../features-notifications.md)
