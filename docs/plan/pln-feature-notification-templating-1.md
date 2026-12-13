---
goal: Render templated email notifications before outbox admission
version: 1.0
date_created: 2026-12-04
status: Planned
tags: [feature, notifications, templating]
---

# Introduction

![Status: Planned](https://img.shields.io/badge/status-Planned-blue)

Add an opt-in content preparation step to typed notification admission. Each participating message type supplies its own resolver and strategies. Email is the first implementation. Its supplied-content strategy uses the caller's subject and bodies, and its optional template strategy renders a named template with a typed model. Both produce a detached `EmailMessage` for the shared admission flow.

## 1. Requirements & Constraints

- **REQ-001** Allow callers to queue a templated email with a template name, a typed model, an optional culture, and the existing delivery window options. Use the existing ID semantics. Callers supply a stable, nonempty ID when they need submission replay.
- **REQ-002** Add nullable `EmailMessage.Culture`. On the templated path, use the per-call culture override first, then the message culture, then the renderer's configured default. Normalize the selected explicit culture and reject an invalid value before rendering. Pass the selected culture to the renderer for both template selection and formatting. The renderer owns template fallback.
- **REQ-003** When a template is requested and a renderer is configured, require a nonblank rendered subject and plain-text body, plus nonblank HTML when requested. The renderer returns only content fields. The email adapter maps those fields onto the detached email and preserves the ID, sender, recipients, headers, priority, attachments, and inline resources. Missing required content returns a failed result before admission commits.
- **REQ-004** With no template request, queue the supplied subject and bodies through ordinary email admission. With a template request and no renderer, queue the supplied subject and bodies as fallback if they pass ordinary email validation. If no valid fallback body is supplied, return a failure. A configured renderer's failure, including a missing template after culture fallback, returns a render failure. Issue a receipt only after the final email has been committed.
- **REQ-005** Reuse the same rendered content for delayed delivery, automated retries, and operator retries. Preserve same-ID receipt lookup for matching submissions, including after a template edit.
- **REQ-006** Run both email submission routes through one asynchronous content strategy contract. A strategy resolver selects the template strategy only when the caller requests a template and the host has registered that strategy. It selects the built-in supplied-content strategy for ordinary email and for the no-renderer fallback.
- **REQ-007** Define the resolver and strategy contracts over `TMessage : INotificationMessage`. Register one active resolver for each participating closed message type. Hosts can replace the built-in resolver for a type without affecting other types. A resolver selects synchronously from explicitly injected strategies and returns `Result<INotificationContentStrategy<TMessage>>`. Admission stops on a failed selection. The selected strategy performs preparation and returns `Result<TMessage>` with the prepared message. Email owns subject and body mapping. Other types can define their own content and selection rules. Types without a resolver can queue supplied content. A new explicit template request requires a resolver for the message type.
- **REQ-008** Expose templated email admission through `ITemplatedEmailService`. Use extension methods for convenience overloads. Keep ordinary submission, status, and cancellation on `INotificationService<EmailMessage>`.
- **REQ-009** The host renderer receives one logical template name, the typed model, optional culture, and the HTML flag. The future DevKit adapter owns template suffixes and shared-body lookup.
- **REQ-010** Snapshot the concrete template request once for fingerprinting and strategy execution. Fingerprint it before resolving a strategy. Include the model bytes produced by the existing Notifications serializer as an opaque value so ordinary JSON property sorting does not alter them. Keep one model contract per logical template name. Return a validation failure if serialization changes the model's runtime type. Exclude renderer configuration, resolved templates, and rendered output. Preserve the existing ordinary-email fingerprint algorithm.
- **CON-001** Keep regular `INotificationService<EmailMessage>` submissions and existing email payloads compatible. Use the existing outbox schema, SMTP transport, delivery worker, and retention policy.
- **GUD-001** Share the admission lifecycle across future message types. Let each message type define how rendered content maps to its own payload.
- **SEC-001** Keep the model out of the stored delivery payload and out of logs. Protect the rendered message and stored submission fingerprint through the existing outbox content-protection settings. Return safe render diagnostics without model values or rendered content.

## 2. Implementation Steps

### Implementation Phase 1

- **GOAL-001** Queue a localized email with a host-provided renderer. Prove the path through the regular outbox and SMTP delivery flow.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-001 | In `src/Application.Notifications/Templating/`, define a synchronous resolver for `TMessage` that returns a selected content strategy or a failed result, and an asynchronous strategy contract that returns `Result<TMessage>` from a detached message and the optional template request. Keep the template name, typed model, and culture override available to strategies. Keep email-specific options such as HTML on the email request. Add nullable `Culture` to `EmailMessage` in `src/Application.Notifications/EmailNotificationMessage.cs` and preserve the existing JSON shape when omitted. Implement the email resolver, supplied-content strategy, and optional template strategy backed by a host-provided renderer. Use an HTML flag defaulting to false. Snapshot the message and model before invoking the strategy. | | |
| TASK-002 | In `src/Application.Notifications/NotificationService.cs`, share the admission sequence with the templated path. Fingerprint the original request using a distinct templated submission discriminator, the email envelope, template name, serialized model, normalized requested culture, HTML flag, and normalized delivery window. Check existing IDs before calling the renderer. Preserve the existing fingerprint algorithm for regular messages and reuse the concurrent-writer replay check. Depends on TASK-001. | | |
| TASK-003 | After the shared replay check, look up the resolver registered for the exact `TMessage`. If registered, resolve and invoke one strategy with caller cancellation. Feed the prepared message into the existing type-specific preparation and validation, binary extraction, encryption, commit, and post-commit wake-up. For message types without a resolver, continue with the detached input for supplied-content submissions and return a validation failure for new template requests. A failed strategy result ends admission before commit. Keep strategy execution out of the outbox worker and keep `NotificationTypeOptions.Prepare` synchronous. Depends on TASK-001 and TASK-002. | | |
| TASK-004 | Expose `WithContentResolver<TResolver>()` in the email builder and in `NotificationTypeOptions<TMessage>` for custom transports. Bind the resolver to the message type being configured. Register the built-in email resolver and supplied-content strategy when email is configured. Use `AddEmail(email => email.WithTemplating())` for the default registered email template strategy and `WithTemplating<TStrategy>()` for a specific implementation. Keep the supplied-content fallback available without a template strategy. Extend `docs/features-notifications.md` with a fictional reservation example covering message culture, explicit override, and caller-supplied fallback. Depends on TASK-001 through TASK-003. | | |

### Implementation Phase 2

- **GOAL-002** Use the planned DevKit template engine through an optional adapter once its render APIs are available.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-005 | Add an optional integration project referencing Notifications and the Templating contracts. Use the same model and requested render context for all parts. Ask Templating to resolve `<name>.subject` for text. For each requested body, supply ordered candidate names to Templating. The text candidates are `<name>.body.text` and `<name>.body`. The HTML candidates are `<name>.body.html` and `<name>.body`. Templating owns the default culture and fallback chain. The lookup must try both names at the current culture before considering the next culture. Render HTML only when `IncludeHtml` is set. Propagate other errors and fail admission if any required part remains unavailable. Depends on Phase 1 and DEP-002. | | |
| TASK-006 | Verify default culture, explicit culture, and regional-to-parent fallback through the real engine adapter. Document template names, renderer registration, and the possibility that a subject and body resolve at different fallback levels. Depends on TASK-005. | | |

## 3. Alternatives

- **ALT-001** Render in the SMTP transport. This would allow template edits to change the contents of an already accepted submission during delivery retries. Exact-version selection is reserved in the templating spec.
- **ALT-002** Render before calling the ordinary email queue API. This works for application-owned helpers that can resubmit identical rendered content. The opt-in DevKit API checks the original input before rendering so a changed template still yields the prior receipt for a matching request.
- **ALT-003** Put templates and models on `EmailMessage`. This would couple the durable delivery payload to rendering inputs and require the delivery worker to resolve them.

## 4. Dependencies

- **DEP-001** Phase 1 uses the existing Notifications outbox. Rendering is available when the host supplies a renderer. Email with supplied content works without any templating dependency.
- **DEP-002** Phase 2 requires the planned `IDocumentTemplateEngine`, `TemplateRenderContext`, text and HTML renderers, and Templating's culture-aware resolution. The integration requires culture-first ordering across multiple candidate names. The contract can expose ordered candidates in one call or provide an equivalent lookup operation. Keep the culture rules and fallback chain in Templating.

## 5. Files

- **FILE-001** `src/Application.Notifications/Templating/` for the email-specific API and renderer contract, and `src/Application.Notifications/EmailNotificationMessage.cs` for optional culture.
- **FILE-002** `src/Application.Notifications/NotificationService.cs` and `src/Application.Notifications/Builder/` for shared admission and opt-in registration.
- **FILE-003** `tests/Application.UnitTests/Notifications/` for focused rendering and admission tests.
- **FILE-004** `docs/features-notifications.md` for the setup and submission example.

## 6. Testing

- **TEST-001** A per-call culture overrides the message culture. A message culture reaches the renderer when no override is supplied. When both are omitted, use the renderer's default. An invalid selected culture rejects the request before rendering.
- **TEST-002** Verify subject, plain-text body, optional HTML, and attachments reach SMTP from the stored message. Change the renderer after admission and verify a deferred attempt or retry still uses the stored content.
- **TEST-003** A missing template, failed render, cancellation during rendering, or invalid rendered subject produces no outbox row. A missing requested HTML body fails the whole submission.
- **TEST-004** A repeated ID with the same serialized input after normalization returns the original receipt without rendering again, including after archive. Changes to model, template, culture, destination, HTML flag, or schedule produce a conflict. Competing matching submissions produce one committed row.
- **TEST-005** An existing direct email submission still queues and replays with its original fingerprint. An email submitted through either path is delivered by the same SMTP worker.
- **TEST-006** Run the Notifications tests with `dotnet test tests/Application.UnitTests/Application.UnitTests.csproj --filter FullyQualifiedName~Notifications`. Run the shared outbox integration tests if the admission refactor changes provider-facing behavior.
- **TEST-007** With no renderer registered, direct email and a templated request with valid fallback both queue successfully. A templated request without a valid fallback fails. A renderer failure still fails when fallback content was supplied. Replaying a fallback submission after a renderer is registered returns its original receipt and preserves the stored content.
- **TEST-008** Ordinary email uses the supplied-content strategy even when the template strategy is registered. Both strategy results go through the same admission validation and commit.
- **TEST-009** Register email and a test print message type with separate resolvers. Verify each submission invokes only its own resolver and strategy, persists its own prepared message shape, and routes through its registered transport. Verify a type without a resolver queues supplied content and rejects new template requests.
- **TEST-010** Verify that the shared body at the requested culture wins over a format-specific body at a parent or neutral culture. Verify that a format-specific body wins over the shared body at the same culture. Cover text-only requests, one format-specific body with the other using the shared template, and both bodies using the shared template. A validation or render error fails admission. Exhausting both names across the culture chain also fails admission.

## 7. Risks & Assumptions

- **RISK-001** Rendering adds time before the outbox commit. Pass caller cancellation through every render and apply the renderer's execution limits.
- **RISK-002** Two concurrent requests for a new ID can both render before insertion. Keep rendering free of external side effects. The outbox still decides which accepted snapshot wins.
- **ASSUMPTION-001** Supplying a culture on ordinary email does not request rendering. Application code can use recipient preferences to set the optional message culture.
- **ASSUMPTION-002** One email uses one culture. Callers queue separate emails when recipients require different languages.
- **ASSUMPTION-003** Email is the first production implementation. A future print message can prepare PDF bytes or a document reference, and a future Teams message can prepare channel text or a card. Each supplies its own typed registrations and keeps its transport responsible for delivery.
- **OPEN-001** Decide the culture-aware lookup API when implementing Templating. The email adapter depends on the lookup order in TASK-005.

## 8. Related Specifications / Further Reading

- [Application Templating specification](../specs/spec-application-templating.md)
- [Application Notifications specification](../specs/spec-application-notifications.md)
- [Notifications guide](../features-notifications.md)
