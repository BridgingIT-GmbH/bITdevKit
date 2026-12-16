---
goal: 'Implement Secrets, Certificates, AccessTokens, and HTTP Clients as independent DevKit features that work together'
version: '1.0'
date_created: '2026-12-14'
last_updated: '2026-12-14'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: ['feature', 'common-utilities', 'integrations', 'secrets', 'certificates', 'access-tokens', 'http-clients']
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-brightgreen)

A shipping client can send an API key directly. It can also request `shipping-token`, sign an OAuth assertion with `shipping-client`, and load the certificate from `shipping-pfx` in Secrets. Both setups must work. The longer path is an acceptance test for composition. Applications register only the features they use.

This plan uses the four specifications at commit `0b325f9df` as its baseline. The task names for new files and symbols are implementation choices. Preserve the public examples and observable behavior in the specifications. Webhooks, remote signing, delegated user tokens, and a distributed credential cache are outside this plan.

## 1. Requirements & Constraints

| ID | Contract | Verification |
|---|---|---|
| REQ-001 | Keep the four registrations independent. Resolve named certificates and fixed-scope application tokens only. Resolve arbitrary keys through exactly one selected Secrets provider. Preserve native named and typed `IHttpClientBuilder` registrations. | TEST-001, TEST-011 |
| REQ-002 | Merge configuration first and explicit fluent assignments last, including `false`. Merge compatible requirements. Report equal-priority conflicts in either module order before source I/O. Freeze registration structure at startup and reread referenced values at their specified use points. | TEST-001, TEST-005 |
| REQ-003 | Allow one Secrets store per host with case-insensitive keys, text and binary values, explicit disclosure, metadata, local cache controls, and provider-wide opt-in writes. Apply the same permissions to every key. | TEST-002, TEST-006, TEST-007 |
| REQ-004 | Gate **every** EF Secrets path on the named context. Delay seeding, configuration publication, and dependent work. Support SQL Server, PostgreSQL, SQLite, and a separate LiteDB store. Qualify 100,000 names and 500,000 versions per store. | TEST-006, TEST-011 |
| REQ-005 | Load, validate, lease, rotate, and monitor named X.509 certificates. Keep outstanding leases usable. Support partner roots, HTTPS, JWT, Data Protection, SMTP, OAuth, and API mutual TLS. | TEST-003, TEST-008, TEST-009 |
| REQ-006 | Acquire backend tokens on demand. Share loads, cache by purpose, renew, invalidate, and preserve a usable token through a failed renewal. Distinguish ordinary credentials from explicit certificate binding. | TEST-004, TEST-008 |
| REQ-007 | Compose HTTP authentication, idempotency, resilience, chaos, and configured external checks. Limit retries across one logical request. Keep actual endpoint observations separate from local failures and simulations. | TEST-005, TEST-008 |
| REQ-008 | Share optional Azure identity configuration across three independent adapters. Keep SMTP and Broadcasting contracts at their existing layer boundaries. | TEST-007, TEST-009 |
| REQ-009 | Supply structured lifecycle logs, bounded status, metrics, and readiness without a dashboard. Provide one Integrations page with five tabs and a separate Secrets page. Document each feature and its combinations during implementation. | TEST-010, TEST-011, TEST-012 |

- **SEC-001** Keep local and hosted defaults identical. Permit explicit development HTTP and supported empty values. Warn for explicit per-client and per-issuer validation bypasses. Mutual TLS always requires TLS and a usable client certificate.
- **SEC-002** Apply each builder's own requirements. `RequireHttps()` enforces HTTPS and server validation. `RequireAuthentication()` blocks anonymous access and blank credentials. OAuth secret methods accept `allowEmpty: false`. Use `WithEncryption(true)` to require encrypted storage. Block incompatible consumers before reading a cached token. Preserve unrelated authentication and dashboard policies.
- **SEC-003** Never substitute an absent credential for a failed lookup, retry anonymously, follow a credential redirect, or log credentials. Skip an explicitly disabled bearer reference only if the HTTP client permits it. Keep its other authentication methods.
- **CON-001** Use `Result<T>` and `Result` for new service, provider, and factory operations, typed sanitized failures, and `OperationCanceledException` for caller cancellation. Preserve framework signatures. Keep throwing `GetRequiredAsync` extensions outside provider interfaces.
- **CON-002** Log one safe error per invalid registration and keep the host and unrelated registrations running. The sole fatal case is a mandatory Kestrel HTTPS binding without a usable certificate. Never fall back to another certificate or plain HTTP.
- **CON-003** Preserve layer boundaries. `Common.Secrets` owns the Secrets runtime. `Common.Utilities` owns the typed read interface and the other integration runtimes. `Common.Abstractions` supplies shared data and change notifications. Keep EF Core, LiteDB, Azure SDKs, ASP.NET Core, SMTP, `Application.Caching`, and `INotifier` out of the common packages. Use UTC `DateTimeOffset`, injected `TimeProvider`, fresh operation scopes, and host cancellation.
- **GUD-001** Follow `AGENTS.md`, `.editorconfig`, and `.github/copilot-instructions.md`. Document public declarations with XML summaries and examples. Use xUnit, Shouldly, NSubstitute, and `sut`. Use generated fixtures and fictional names. Keep credentials and execution artifacts out of source control.
- **PAT-001** Each feature owns its options, keyed state, and immutable status. Follow explicit references once at startup and track only the current lookup chain at runtime. Do not introduce a central registry, event bus, or provider fallback chain.

Use this registration in TASK-075 and TASK-083. Register the host context and migrator first. Supply the connection and encryption keys through earlier configuration. Put the PFX and password in the two seed entries. Set `issuer` to the fixture's HTTPS issuer URL. Set the client base address and health endpoint under `HttpClients:shipping`. Verify that both survive the fluent assignments.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef
        .WithEncryption()
        .WithSeeds()
        .WithConfigurationProvider())
    .AllowSecretOperations());

services.AddCertificates(certificates => certificates
    .Add("shipping-client", certificate => certificate
        .FromSecret("shipping-pfx")
        .WithPasswordFromSecret("shipping-password")));

services.AddAccessTokens(tokens => tokens
    .Add("shipping-token", token => token
        .WithAuthority(issuer)
        .WithClientId("shipping-service")
        .WithClientAssertionCertificate("shipping-client")
        .WithScopes("shipping.read")));

services.AddHttpClient("shipping")
    .Configure(configuration, c => c
        .WithAccessToken("shipping-token")
        .WithMetrics()
        .WithResilience());
```

Implement the proposed `WithClientAssertionCertificate` method in TASK-051 for `private_key_jwt`. Run the following variants separately.

| Variant | Change | Expected dependency boundary |
|---|---|---|
| Direct HTTP | Replace the bearer reference with a literal development API key. Omit the other three registrations. | The API receives the key. Zero token, certificate, or secret reads. |
| Client secret | Use `WithClientSecretFromSecrets("shipping-secret")` with a text seed. Omit Certificates. | A cache hit needs no secret read. An issuer call reads the current credential. |
| Signed assertion | Use the registration above. Rotate the signing certificate while a token is valid. | Renewal uses the new signer. The API receives no client certificate. |
| Bound mTLS | Select explicit binding and the same client certificate at the issuer and API. | The next request after rotation uses a matching token and certificate generation. |

## 2. Implementation Steps

Start a phase when all goals listed under its prerequisites pass. Within each phase, run rows concurrently unless a row begins with `After`. That prefix lists each additional prerequisite task or goal for the row. Paths are relative to the repository root. Create absent files. A bare filename in a task uses the directory of the preceding full filename. Each row includes its focused tests under the corresponding test in section 6. Keep work on the same file sequential. Run top-level builds and tests one at a time per worktree.

A goal passes when every task in its table is complete and its named test passes. Record `✅` and the UTC completion date in the row only after verification. Leave both cells empty until then. Check the template, links, task IDs, dependencies, and test references before starting execution.

| Work that can proceed together | Required output | First combined check |
|---|---|---|
| Phases 2, 3, 4, and 5 after phase 1 | Four independently registered runtimes | Run each with the other three absent. |
| Phase 6 after phase 2, alongside phases 3 through 5 | EF Core and LiteDB stores behind the same contract | Count database connections before releasing readiness. |
| Phase 7 after phase 1, with individual adapter prerequisites | Optional Azure package and selected identity | Run each vault adapter with no AccessTokens registration. |
| Phase 8 after phases 2 through 5 | Shared transport rules and explicit credential references | Run the full shipping chain against an in-memory store. |
| Phases 9 and 10 after phase 8 | Host adapters and dashboard | Run each adapter and page independently. |
| Phase 11 after phases 6, 7, 9, and 10 | Cross-feature tests and storage measurements | Repeat the shipping chain with delayed EF startup and two hosts. |
| Phase 12 after phase 11 | Verified customer guides and release checks | Build the solution and the documentation site. |

### Implementation Phase 1

- GOAL-001: Establish configuration, failure, and telemetry conventions. Both module orders yield the same result and no provider calls during validation.
- Prerequisites: None.
- Verification: TEST-001.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-001 | In `src/Common.Utilities/Integrations/IntegrationSettings.cs`, implement `Resolve` with `OptionsConfigurationOverlay.Apply` followed by explicit `OptionsPatch.Apply` assignments from `src/Common.Options/`. Combine compatible requirements and required usages. Keep delegates, credentials, and live certificates outside the serializable patch. Freeze the result after composition. Preserve value references separately. | ✅ | 2026-12-14 |
| TASK-002 | In `src/Common.Utilities/Integrations/IntegrationError.cs`, derive typed errors from `src/Common.Results/Errors/Error.cs`. Record feature, operation, and bounded reason. Distinguish invalid configuration, a blocked credential, `SecretsNotReady`, `CircularDependency`, timeout, and a remote rejection. Propagate caller cancellation without wrapping it. Strip raw exceptions and payloads at the boundary. | ✅ | 2026-12-14 |
| TASK-003 | After TASK-002. In `src/Common.Utilities/Integrations/LookupChain.cs`, implement `ValidateReferences` over each feature's declared references and `Enter` with immutable async-flow frames keyed by feature and case-insensitive name. Check before joining work. Restore the parent in `finally`. Fail reentry once with a sanitized chain and skip retries. Separate callers may share work. | ✅ | 2026-12-14 |
| TASK-004 | In `src/Common.Utilities/Metrics/MetricsFeatureNames.cs`, extend `Resolve` and `RecordingFeatures` for `certificates`, `secrets`, `httpclients`, and `access_tokens`. Recognize the complete `bdk_access_tokens_` prefix before the first-underscore split. In `tests/Common.UnitTests/Utilities/Metrics/IntegrationMetricsTests.cs` verify all four families and preserve `http`, `custom`, and unrelated `bdk_access_*` handling. | ✅ | 2026-12-14 |
| TASK-005 | After TASK-001, TASK-003. In `tests/Common.UnitTests/Utilities/Integrations/IntegrationTestHost.cs`, implement `BuildHost` with a controlled `TimeProvider`, counting sources, blocked completions, a counting transport, a structured log sink, and a `MeterListener`. In `IntegrationSettingsTests.cs` in that directory, exercise explicit false, conflicting source order, no source calls, and concurrent flows. | ✅ | 2026-12-14 |

### Implementation Phase 2

- GOAL-002: Deliver Secrets in a worker without a database or web host. One provider serves all keys and one health check reports provider availability.
- Prerequisites: GOAL-001.
- Verification: TEST-002.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-006 | In `src/Common.Secrets/SecretsBuilder.cs` and `ServiceCollectionExtensions.cs` in the same folder, implement `AddSecrets`, `WithCache`, and `AllowSecretOperations`. Select one host-scoped backend after merging modules. Coalesce identical selections. Missing or conflicting selections block store calls and report configuration errors. Bind configuration through `Secrets` and apply explicit code over it. Expose read, list, write, restore, recovery, probe, and maintenance capabilities. | ✅ | 2026-12-14 |
| TASK-007 | In `src/Common.Abstractions/Secrets/SecretContracts.cs`, implement `Reveal` and `GetDisplayValue` for the appropriate types. Copy bytes in both directions. Default `IsSecret=true`. Omit payloads from string conversion, serialization, and structured fields. Expose only explicitly non-secret text through `SecretValue.GetDisplayValue()`. Require a fresh provider version check for dashboard display. Preserve content type, version, expiry, whitespace, and sensitivity. | ✅ | 2026-12-14 |
| TASK-008 | After TASK-006, TASK-007. In `src/Common.Utilities/Integrations/ISecretProvider.cs`, `src/Common.Secrets/ISecretService.cs`, and `src/Common.Secrets/SecretProvider.cs`, separate the public read facade from backend operations. Return `Result<SecretValue>`, `Result<BinarySecretValue>`, and `Result` from `GetAsync`, `GetBinaryAsync`, and `CheckHealthAsync` respectively. Check usability of the current version and reject wrong types. Never read a previous version as fallback. | ✅ | 2026-12-14 |
| TASK-009 | After TASK-008. In `src/Common.Secrets/Sources/LocalSecretSources.cs`, implement `ReadAsync` for a dedicated configuration section, environment prefix, directory, in-memory map, async DI factory, and custom provider. Reject scope escape and case collisions. Supply read-only metadata for configuration, environment, and files. Probe availability without secret reads. Keep literal values separate from references. | ✅ | 2026-12-14 |
| TASK-010 | After TASK-008. In `src/Common.Secrets/SecretCache.cs`, implement `GetOrLoadAsync`, `RefreshAsync`, `InvalidateAsync`, and `InvalidateAllAsync`. Share one read per normalized key. Cache successes only until the earlier absolute deadline. Bound entries and bytes. Use per-entry and whole-cache generations to discard invalidated late reads. Explicit refresh bypasses cache. Evict confirmed unavailable values. Invalidation issues zero reads. | ✅ | 2026-12-14 |
| TASK-011 | After TASK-010. In `src/Common.Secrets/SecretService.cs`, implement `ListAsync`, `ListDeletedAsync`, `ListVersionsAsync`, `GetInfoAsync`, and the three local cache methods. Gate `SetAsync` for text and bytes, `RestoreVersionAsync`, `DisableAsync`, `EnableAsync`, `DeleteAsync`, `RecoverAsync`, and `ReEncryptAllAsync` on the write switch, capability, and store permission. Return metadata and audit every mutation. Distinguish denied, unsupported, and stale revision. | ✅ | 2026-12-14 |
| TASK-012 | After TASK-011. In `src/Common.Secrets/SecretChanges.cs`, implement `OnCommittedAsync`. After commit invalidate local entries, update affected configuration paths, and schedule checks for matching certificate material or passwords in that order. Use optional local callbacks. On refresh failure report the failed publication separately from the committed write. Never broadcast changes or invalidate ordinary bearer tokens. | ✅ | 2026-12-14 |
| TASK-013 | After TASK-008. In `src/Common.Secrets/SecretsHealthCheck.cs` and `SecretStatusProvider.cs`, implement `CheckHealthAsync` and `GetStatus`. Register one `Secrets` check with `ready` and `secrets`. Use one bounded availability probe, zero key reads, and no listing. Map available to Healthy, unsupported to Degraded, invalid selection, waiting, seeding, timeout, and outage to Unhealthy. Retain check time, safe failure, and recovery separately from per-key diagnostics. | ✅ | 2026-12-14 |

### Implementation Phase 3

- GOAL-003: Deliver standalone Certificates. Validate a generated certificate, replace it under concurrent load, and retire it only after the final lease ends.
- Prerequisites: GOAL-001.
- Verification: TEST-003.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-014 | In `src/Common.Utilities/Certificates/CertificatesBuilder.cs`, implement `AddCertificates` and `Add` with code, `Certificates` configuration, or both. Combine case-insensitive names across modules, union usages, and validate one effective source per name. Freeze paths, selectors, references, and thresholds. Reject unknown names without I/O. Register `ICertificateProvider` and `ICertificateStatusProvider` once. | ✅ | 2026-12-14 |
| TASK-015 | After TASK-014. In `src/Common.Utilities/Certificates/Sources/CertificateSources.cs`, implement `FromFile`, `FromPemFile`, `FromStore`, `FromConfiguration`, `FromCertificate`, `FromFactory`, and `FromProvider<TProvider>`. Load PFX, P12, CER, CRT, DER, Base64, and PEM with optional separate keys. Resolve passwordless, code-only literal, referenced configuration, or async DI passwords on every attempt. Reject inline configured passwords and missing references. Preserve ambiguous import failures. | ✅ | 2026-12-14 |
| TASK-016 | After TASK-014. In `src/Common.Utilities/Certificates/CertificateValidator.cs`, implement `Validate` and `SelectStoreCertificate`. Apply dates, private key, usage, EKU, optional chain, revocation, identity, and custom checks before subject selection. Use `PreferNewestValid()` by default and select the latest eligible UTC `NotBefore`. Fail ties and `RequireUnique` overlaps. Distinguish no match from no valid candidate. Preserve thumbprint pins and decryption-only history. | ✅ | 2026-12-14 |
| TASK-017 | After TASK-015, TASK-016. In `src/Common.Utilities/Certificates/CertificateProvider.cs` and `CertificateLease.cs`, implement `GetAsync` returning `Result<CertificateLease>`, `GetRequiredAsync`, and `Dispose`. Share one attempt per name, isolate cancelled waits, validate cache hits, and atomically swap generations. Own all sources except borrowed `FromCertificate` by default. Honor `WithOwnership`. Dispose late, rejected, and retired owned instances exactly once when unused. | ✅ | 2026-12-14 |
| TASK-018 | After TASK-017. In `src/Common.Utilities/Certificates/CertificateLoadingService.cs`, implement `IHostedLifecycleService.StartingAsync` for `OnStartup` before binding. Await one attempt per eligible name. Start `InBackground` after application start. Leave `OnDemand` untouched until use or authorized Load. Defer `SecretsNotReady` without blocking startup. Expire attempts after 30 seconds. Only host stop or timeout cancels shared work. | ✅ | 2026-12-14 |
| TASK-019 | After TASK-017. In `src/Common.Utilities/Certificates/CertificateReloadWorker.cs`, implement `ExecuteIterationAsync`, `ReloadAsync`, `ReloadAllAsync`, and `RetryAsync`. Debounce file and key changes via `Debouncer.DebounceAsync`. Observe referenced value changes and poll eligible sources. Preserve fixed instances, unused registrations, and pins. Join manual retries. Retain a still-valid certificate after a failed reload unless `FailOnReloadError`. Reject expired or revoked material immediately. | ✅ | 2026-12-14 |
| TASK-020 | After TASK-018, TASK-019. In `src/Common.Utilities/Certificates/CertificateStatusProvider.cs` and `CertificatesHealthCheck.cs`, implement immutable `GetAll`, `GetStatus`, and optional `WithHealthChecks` for `Certificates` tagged `ready` and `certificates`. Separate validity, last attempt, active generation, replacement, recovery, and lease count. Evaluate dates hourly even without reload. Log transitions once. Aggregate the worst independent condition using TEST-003. | ✅ | 2026-12-14 |

### Implementation Phase 4

- GOAL-004: Deliver standalone AccessTokens. Ten concurrent requests share one acquisition, and cancellation of one wait leaves that acquisition running.
- Prerequisites: GOAL-001.
- Verification: TEST-004.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-021 | In `src/Common.Utilities/AccessTokens/AccessTokensBuilder.cs`, implement `AddAccessTokens`, `Add`, `WithScopes`, and `Enabled`. Fix purpose and scopes per case-insensitive name. Validate only the selected enabled source. Disabled registrations skip source creation, validation, renewal, and health. Reject unknown, invalid, and disabled direct reads distinctly. | ✅ | 2026-12-14 |
| TASK-022 | After TASK-021. In `src/Common.Utilities/AccessTokens/AccessToken.cs` and `Sources/TokenSources.cs`, implement `AcquireAsync` for configured tokens, DI factories, and custom providers. Return redacted `AccessToken` data with type and UTC expiration. Prefer issuer expiry. Require `ExpiresAt` or `IssuedAt` plus positive `Lifetime` for fixed tokens. Only fresh issuance can start a configured lifetime at acquisition. | ✅ | 2026-12-14 |
| TASK-023 | After TASK-022. In `src/Common.Utilities/AccessTokens/AccessTokenProvider.cs`, implement `IAccessTokenProvider.GetAsync`, `RenewAsync`, and `InvalidateAsync` with a host-local entry per purpose. Share attempts, detach cancelled waits, time out at 30 seconds, and protect publication with a generation check. Renew on first use in the final 10 percent of lifetime capped at five minutes. Provide `GetRequiredAsync` as an extension. | ✅ | 2026-12-14 |
| TASK-024 | After TASK-023. In `src/Common.Utilities/AccessTokens/TokenRenewalWorker.cs`, implement opt-in `ExecuteIterationAsync` and `ScheduleRetry`. Use exponential delay for renewal failures. Clear backoff on recovery. Serve cached tokens only before expiry and only while unrejected and still bound correctly. Suppress cyclic retries. Expose one forced renewal path shared by background and manual operations. | ✅ | 2026-12-14 |
| TASK-025 | After TASK-023. In `src/Common.Utilities/AccessTokens/AccessTokenStatusProvider.cs` and `AccessTokensHealthCheck.cs`, implement `GetStatus`, `GetAll`, and optional `AccessTokens` readiness. Use `Required` by default and support `Optional` as for certificates. Expose current usability, expiration, next renewal window, and bounded attempt history. Separate natural idle expiry from failure. Read snapshots without starting or renewing work. Apply TEST-004. | ✅ | 2026-12-14 |

### Implementation Phase 5

- GOAL-005: Deliver a named and typed HTTP pipeline that works without any credential provider. Verify request, attempt, and retry counts at a counting transport.
- Prerequisites: GOAL-001.
- Verification: TEST-005.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-026 | In `src/Common.Utilities/Common.Utilities.csproj` add the centrally pinned `Microsoft.Extensions.Http.Resilience` reference. In `src/Common.Utilities/Http/Clients/HttpClientBuilderExtensions.cs`, implement `Configure(configuration)`, `Configure(configuration, callback)`, and `Configure(callback)`. Return the original builder. Bind `HttpClients:{builder.Name}` only when supplied. Apply base address, headers, timeout, and optional features once. Preserve existing handlers and correlation propagation. | ✅ | 2026-12-14 |
| TASK-027 | After TASK-026. In `src/Common.Utilities/Http/Clients/HttpAuthenticationOptions.cs`, implement `Resolve`. Apply explicit code credentials before validation. Replace competing Basic and bearer writers to `Authorization` and replace the configured API key with a fluent key. Retain independent headers and mTLS. Reject remaining same-level conflicts. Never resolve a displaced credential. Validate selected references at startup without provider calls. | ✅ | 2026-12-14 |
| TASK-028 | After TASK-026. In `src/Common.Utilities/Http/Transport/OriginPolicy.cs` and `RequestPurpose.cs`, implement `Approve` on the final absolute scheme, host, and effective port. Reject unapproved destinations and HTTPS downgrades before resolving credentials. Disable automatic redirects. Separate application traffic, health, discovery, token, secret, and Broadcasting traffic with internal dispatch context outside wire headers. | ✅ | 2026-12-14 |
| TASK-029 | After TASK-027, TASK-028. In `src/Common.Utilities/Http/Clients/OutboundRequestHandler.cs`, implement `SendAsync` for one logical operation. Apply destination policy, resolve direct API key and Basic values once, then send through the attempt pipeline. Keep credentials off pooled handlers and client defaults. Use `WithIdempotency` and `WithIdempotencyKey` for writes. Preserve a supplied key or generate one UUID once. Separate write retry opt-in from key creation. | ✅ | 2026-12-14 |
| TASK-030 | After TASK-029. In `src/Common.Utilities/Http/Clients/HttpResilience.cs`, implement `WithResilience` with one Microsoft HTTP resilience pipeline. Preserve an existing host pipeline. Use one total deadline including authentication, separate attempt timeouts, breaker, optional rate limit, and the transient rules in DEP-004. Keep retry counters independent of authentication replay. Never retry caller cancellation, blocked credentials, cycles, or streaming bodies. | ✅ | 2026-12-14 |
| TASK-031 | After TASK-029. In `src/Common.Utilities/Http/Clients/ChaosHandler.cs`, implement `WithChaos`, `Enabled`, and `SendAsync`. Default off. Support HTTP errors, 429 with delay, network errors, latency, timeout, 401 and 403 challenges, and custom responses. Filter by method and path, then evaluate ordered rules with independent atomic counters, `First(n)`, `Every(n)`, `Always()`, or probability in [0,1]. Validate positive counts. Support repeatable seeded draws. Apply at most the first firing rule. | ✅ | 2026-12-14 |
| TASK-032 | After TASK-030, TASK-031. In `src/Common.Utilities/Http/Clients/HttpClientPipeline.cs`, implement `Build`. Use one outer operation deadline and credential snapshot, then resilience, then chaos immediately before each eligible transport attempt. An open circuit short-circuits before chaos. Only a completed latency injection can send that attempt. Excluded purposes never consume a rule counter. Expose a separate path for checks that bypasses the application circuit. | ✅ | 2026-12-14 |

### Implementation Phase 6

- GOAL-006: Implement managed stores. Prove zero database activity before readiness on all three EF engines and identical lifecycle behavior on four stores.
- Prerequisites: GOAL-002.
- Verification: TEST-006.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-033 | In `src/Common.Secrets/Storage/SecretEncryption.cs`, implement `WithEncryption`, `WithEncryptionKeyProvider<T>`, `ProtectAsync`, and `UnprotectAsync`. Apply `Secrets:Encryption` with atomic fluent key-set replacement. Handle blank development placeholders before `EncryptionKeyConfiguration.Read`. Use `EncryptionHelper.EncryptAsync` and `DecryptAsync` with an external active or historical 32-byte key. Bind length-prefixed store ID, normalized name, version, type, encoding, and sensitivity to the purpose. Persist format and key ID. Allow blank placeholders unless encryption is explicitly enabled. Warn once and show Encryption disabled. Invalid nonempty keys block the store. Never fall back to plaintext on failure. Apply SEC-002 and TEST-006. | ✅ | 2026-12-14 |
| TASK-034 | In `src/Infrastructure.EntityFramework/Secrets/SecretsDatabaseGate.cs`, implement `TryEnter` and `WaitAsync` using optional `IDatabaseReadyService` with `typeof(TDbContext).Name`. Implement the transition table in DEP-005. Check even before cache hits. Check before creating the operation scope or resolving a context, including health, forced refresh, seeding, and maintenance. Never signal readiness. Count context resolutions, connection attempts, and commands separately from migration traffic. | ✅ | 2026-12-14 |
| TASK-035 | Define `ISecretsContext` in `src/Infrastructure.EntityFramework/Secrets/`. Require the application's context to expose the Secrets sets. Map `__Secrets_Names` and `__Secrets_Versions` using `[EntityTypeConfiguration]` on their entities. Use DEP-006 keys and indexes. Store revision, current version, and status on the name row. Support a host-supplied context with host-owned migrations. Keep payloads out of metadata projections. | ✅ | 2026-12-14 |
| TASK-036 | After TASK-033. In `src/Common.Secrets/Storage/ManagedSecretStore.cs`, implement `SetAsync`, `RestoreVersionAsync`, `DeleteAsync`, `RecoverAsync`, and `ReEncryptAllAsync` over provider transaction and revision operations. Compare expected or observed revision. Commit value, metadata, and history pruning together. Preserve classification on restore. Require resubmission to change classification. Process all retained and recoverable versions in bounded batches. Skip current encryption keys, protect concurrent edits, and report migrated, skipped, and failed counts. | ✅ | 2026-12-14 |
| TASK-037 | After TASK-034, TASK-035, TASK-036. In `src/Infrastructure.EntityFramework/Secrets/EntityFrameworkSecretsProvider.cs`, implement `EntityFrameworkSecretsProvider<TDbContext>` with scoped, gated reads, `AsNoTracking` metadata projections, indexed continuations, atomic writes, and a schema-only `CheckHealthAsync`. In `SecretsBuilderExtensions.cs` implement `WithEntityFramework<TDbContext>` for no arguments, callback only, and configuration with callback. Keep encryption, seeding, and configuration publication independent. | ✅ | 2026-12-14 |
| TASK-038 | After TASK-036. In `src/Infrastructure.LiteDB/Secrets/LiteDbSecretsProvider.cs` and `LiteDbSecretsBuilderExtensions.cs`, implement `WithLiteDb` via `RegisterLiteDbFeature("secrets", ["names", "versions"], configure)`. Use the existing `LiteDbFeatureDatabase` owner, native equivalent indexes, bounded transactions, encryption options, and schema-only probes. Preserve the prerelease acknowledgement and packaging restriction. | ✅ | 2026-12-14 |
| TASK-039 | After TASK-037. In `src/Infrastructure.EntityFramework/Secrets/SecretsConfigurationProvider.cs`, implement `WithConfigurationProvider`, `IConfigurationSource.Build`, `Load`, and `PublishAsync`. Attach an empty source to the supplied mutable root during registration. Defer I/O to the built host. After the gate opens publish one atomic case-insensitive snapshot of eligible text. Apply indexed `WithPrefix` before decryption. Omit binaries, collisions, and empty path segments. Use DEP-007 mapping. Keep indexer reads free of SQL and writes local to configuration. | ✅ | 2026-12-14 |
| TASK-040 | After TASK-039. In `src/Infrastructure.EntityFramework/Secrets/SecretsSeedStartupTask.cs`, register one `IStartupTask.ExecuteAsync` via `AddStartupTasks().WithTask` when `WithSeeds` is selected. Bind `Secrets:Seeds` or explicit `Add` pairs. Wait off the host startup path. Give this task exclusive initial access for configured inserts only. Create missing names atomically, even with public writes off. Skip existing and deleted names. Complete the pass despite individual failures. Publish once and wake deferred consumers. Share one initializer with the no-seeds path. | ✅ | 2026-12-14 |
| TASK-041 | After TASK-040. In `src/Infrastructure.EntityFramework/Secrets/SecretsConfigurationRefresh.cs`, implement `RefreshPathsAsync` and `ReloadEvery`. Re-evaluate only changed mapped paths and collisions after a write. Expire withdrawn values, notify `IOptionsMonitor<T>`, and support manual root reload. Poll only at an explicit positive interval. On full load failure remove EF values and permit recovery. Never reseed or build a temporary service provider. | ✅ | 2026-12-14 |
| TASK-042 | After TASK-037, TASK-038. In `src/Common.Secrets/Storage/SecretsRetentionWorker.cs`, implement `BackgroundWorkerService.ExecuteIterationAsync` once per managed host. Wait for availability. Sweep due metadata every five minutes, at most ten batches of 100 names each. Recheck revision, deletion, and deadline within the transaction. Remove versions and name atomically. Report skipped, removed, and failed counts through worker diagnostics. Keep retention independent of public writes. | ✅ | 2026-12-14 |

### Implementation Phase 7

- GOAL-007: Supply Azure identity and vault adapters independently. Each adapter must run with a controlled Azure client and the other integrations absent.
- Prerequisites: GOAL-001.
- Verification: TEST-007.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-043 | In `src/Infrastructure.Azure/Infrastructure.Azure.csproj` create a packable `net10.0` project referencing `Common.Utilities` and `Common.Secrets`. Register it in `bITdevKit.slnx` beside the existing Azure projects and reference it in `tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj`. Use the central dependencies in DEP-002. Run `dotnet restore bITdevKit.slnx`. Verify Azure types stay inside the adapter package and its tests. | ✅ | 2026-12-14 |
| TASK-044 | After TASK-043. In `src/Infrastructure.Azure/Identity/AzureCredentialOptions.cs`, implement `WithManagedIdentity` with and without client ID, `WithWorkloadIdentity`, and `WithAzureCredential`. Resolve explicit code or configuration selections once per identity. Reuse the selected `TokenCredential` and propagate cancellation. Reject fallback and interactive selection. Supply a Key Vault bootstrap key provider independent of the selected Secrets store. | ✅ | 2026-12-14 |
| TASK-045 | After TASK-044, GOAL-002. In `src/Infrastructure.Azure/Secrets/AzureKeyVaultSecretsProvider.cs`, implement `WithAzureKeyVault` using `SecretClient`. Read current values directly and list metadata with native continuation. Preserve version IDs, classification tags, encoding, and expiry. Enforce DEP-008. Complete native delete and recovery before success. Support restore without purge, DevKit encryption, or local retention. Probe vault reachability without listing. | ✅ | 2026-12-14 |
| TASK-046 | After TASK-044, GOAL-003. In `src/Infrastructure.Azure/Certificates/KeyVaultCertificateSource.cs`, implement `FromAzureKeyVault` and `LoadAsync` using `CertificateClient`. Respect a pinned version. Retrieve corresponding exportable material for private operations. Reject a public-only result when a private key is required. Poll unpinned versions through the certificate worker. Exercise this source without Secrets or AccessTokens. | ✅ | 2026-12-14 |
| TASK-047 | After TASK-044, GOAL-004. In `src/Infrastructure.Azure/AccessTokens/AzureAccessTokenSource.cs`, implement `AcquireAsync` with the selected credential and fixed scopes. Pass issuer expiration through unchanged. Count one source attempt per credential call even on an SDK cache hit. Exercise the adapter without either vault source. | ✅ | 2026-12-14 |

### Implementation Phase 8

- GOAL-008: Connect the four runtimes without requiring a database, Azure, or a dashboard. Verify the complete shipping chain, trust isolation, and a real rotation between acquisition and dispatch.
- Prerequisites: GOAL-002, GOAL-003, GOAL-004, GOAL-005.
- Verification: TEST-008.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-048 | In `src/Common.Utilities/Certificates/Sources/SecretCertificateSource.cs`, implement `FromSecret`, `WithPasswordFromSecret`, and `LoadAsync`. Import PFX, P12, DER, or PEM in memory. Resolve content and password independently. Subscribe to readiness and committed changes, including passwords on files. Wake only deferred or active loads. Bypass both caches on manual reload. Keep a usable previous pair through partial replacement. | ✅ | 2026-12-14 |
| TASK-049 | In `src/Common.Utilities/Http/Transport/CertificateTransport.cs`, implement `WithClientCertificate`, `WithTrustedCertificateAuthority`, `IgnoreServerCertificateValidation`, and `SendAsync`. Default to system trust. Use only selected roots when configured. Retain hostname, dates, usage, and chain validation. Separate connection pools by purpose, effective trust, client identity, and certificate generations. Use a fresh pool on rotation and drain the old one through response disposal. | ✅ | 2026-12-14 |
| TASK-050 | After TASK-049. In `src/Common.Utilities/AccessTokens/OAuth/OAuthDiscovery.cs`, implement `WithAuthority`, `WithTokenEndpoint`, and `ResolveEndpointAsync`. Require one source. Isolate OAuth transport from API handlers. Send no credentials or client certificate on OAuth or OIDC discovery. Validate exact issuer including path and approved endpoint origin. Cache by issuer, protocol, and effective trust generation. Recheck destination on hits. Revalidate after root rotation. An explicit endpoint skips discovery. | ✅ | 2026-12-14 |
| TASK-051 | After TASK-050. In `src/Common.Utilities/AccessTokens/OAuth/ClientCredentialsSource.cs`, implement `AcquireAsync`. Resolve one configured secret or `WithClientSecretFromSecrets` only on acquisition or renewal. Default to `client_secret_basic`. Support explicit `client_secret_post`, a leased `private_key_jwt` signing key, or mTLS. Honor advertised methods. Reject disallowed methods, redirect, and lookup failure before sending credentials. Keep discovery and token trust identical. | ✅ | 2026-12-14 |
| TASK-052 | After TASK-049. In `src/Common.Utilities/Http/Clients/HttpCredentialResolver.cs`, implement `WithApiKeyFromSecret`, `WithAccessToken`, and `ResolveAsync`. Resolve API keys and Basic passwords once per operation. Check token compatibility before cache access. Enforce hostname validation unless the client explicitly opts out for development. `IgnoreServerCertificateValidation(false)` restores the selected trust policy. Skip an explicitly disabled bearer only under SEC-003. Missing dependencies yield zero API attempts. Keep the token endpoint's client identity separate from API mTLS. | ✅ | 2026-12-14 |
| TASK-053 | After TASK-051, TASK-052. In `src/Common.Utilities/AccessTokens/CertificateBinding.cs`, implement `AcquireBoundAsync` and `TryMatch`. Match the exact certificate generation used for token acquisition against the leased API connection before dispatch. On rotation invalidate only affected bound entries. Discard late completions and reacquire a matching pair within the original deadline. Preserve ordinary bearer tokens through credential rotation. | ✅ | 2026-12-14 |
| TASK-054 | After TASK-053. In `src/Common.Utilities/Http/Clients/BearerChallengeHandler.cs`, implement `HandleChallengeAsync`. Only a 401 Bearer `invalid_token` challenge rejects the generation sent. Coalesce real renewals and ignore late invalidations. Allow one eligible replay within the original budget, then invalidate a second rejected replacement. Return the original response when replay is disallowed. Simulated challenges use request-local renewal without evicting or overwriting shared tokens. | ✅ | 2026-12-14 |
| TASK-055 | After TASK-052. In `src/Common.Utilities/Http/Health/ExternalApiCheck.cs`, implement `TestAsync` for a configured client name. Enforce configured nonblank endpoint and `Enabled`. Resolve relative paths and check absolute origins server-side. Inherit effective authentication and trust. An `AllowAnonymous` check uses a separate pool without credentials or client certificate. Reject that override with `RequireAuthentication()`. Apply DEP-009. Record a blocked secret lookup separately without changing endpoint time or outcome. | ✅ | 2026-12-14 |
| TASK-056 | After TASK-054, TASK-055. In `src/Common.Utilities/Http/Health/ExternalApiCheckWorker.cs` and `ExternalApiHealthCheck.cs`, implement `ExecuteIterationAsync` for explicitly scheduled checks and `CheckHealthAsync` over the last result. Apply DEP-009 age and severity rules. Verify manual and scheduled checks bypass an open application circuit and chaos. Reading readiness, console, dashboard, or MCP diagnostics issues no request. | ✅ | 2026-12-14 |
| TASK-057 | After TASK-048, TASK-054, TASK-056. In `tests/Common.UnitTests/Utilities/Integrations/ShippingChainTests.cs`, implement `ResolveShippingAsync` with one in-memory provider, `shipping-pfx`, `shipping-client`, `shipping-token`, and `shipping`. Run a signed assertion and a separate bound mTLS case. Add a custom resolver that reenters the token via the client and verify one `CircularDependency`, zero API dispatches, zero retries, and unrelated callers still succeeding. | ✅ | 2026-12-14 |

### Implementation Phase 9

- GOAL-009: Adopt the same providers in host adapters. Exercise real HTTPS, signing, key protection, SMTP, and two-node Broadcasting across a credential change.
- Prerequisites: GOAL-008.
- Verification: TEST-009.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-058 | In `src/Presentation.Web/Certificates/KestrelCertificateExtensions.cs`, implement `UseNamedServerCertificate`. Force mandatory HTTPS certificate validation before binding, including `OnDemand`. Select the current lease at each TLS handshake. Release it on connection close. Test a stalled EF dependency, both failure policies, and two connections across rotation. | ✅ | 2026-12-14 |
| TASK-059 | In `src/Presentation.Web/Certificates/JwtCertificateExtensions.cs`, implement `WithSigningCertificate` and `WithPreviousSigningKeys` alongside `Authentication/ServiceCollectionExtensions.cs`. Use a fresh lease per signing operation. Await certificate loading before the synchronous JWT resolver selects a public key. Preserve issuer, lifetime and audience checks. Retain previous public keys only by opt-in and matching `kid` until cutoff, expiry, or revocation. Honor explicit historical UTC cutoffs across restarts. | ✅ | 2026-12-14 |
| TASK-060 | In `src/Presentation.Web/Certificates/DataProtectionCertificateExtensions.cs`, implement `ProtectKeysWithNamedCertificate`. Encrypt each new key with the active lease. Restrict explicit historical registrations to old-key decryption. Restart with a persisted test key ring and verify decryption without exposing old keys to general lookup or signing. | ✅ | 2026-12-14 |
| TASK-061 | In `src/Application.Notifications/Builder/NotificationRegistrationExtensions.cs` add `WithAccessToken`, named client certificate, and password-reference options to `SmtpNotificationBuilder`. Adapt `INotificationSmtpTokenProvider.GetAccessTokenAsync` without replacing a customer provider. In `src/Application.Notifications/SmtpNotificationTransport.cs` resolve credentials and hold the lease across `ConnectAsync`, `AuthenticateAsync`, and the send. Respect TLS policy. Refuse anonymous fallback. | ✅ | 2026-12-14 |
| TASK-062 | After TASK-061. In `src/Application.Notifications/NotificationsHealthCheck.cs` and `SmtpNotificationTransport.cs`, change `ProbeTransportAsync` and `CheckHealthAsync` for managed credentials to read the last observed authentication result. Report Not tested initially. Keep active tests explicit and preserve unrelated checks. A local missing secret cannot replace an observed authentication outcome. | ✅ | 2026-12-14 |
| TASK-063 | In `src/Presentation.Web/Broadcasting/BroadcastHttpAuthentication.cs`, `BroadcastingHttpOptions.cs`, and `BroadcastingServiceCollectionExtensions.cs`, split `IBroadcastHttpAuthentication` into named sender configuration and a receiver policy. Keep `WithHttpTransport()` anonymous by default. For `SharedSecret` preserve exact UTF-8 bytes, the Base64 `X-Bdk-Broadcast-Key` header, and `CryptographicOperations.FixedTimeEquals`. By default a missing setting means empty. A missing or empty header matches only that value. Reject malformed, duplicate, or mismatched headers. Implement `IBroadcastPeerTrustPolicy` and a single current value per node for both directions. Migrate existing custom registrations and tests together. | ✅ | 2026-12-14 |
| TASK-064 | After TASK-063. In `src/Presentation.Web/Broadcasting/HttpBroadcastTransport.cs` and `BroadcastingEndpoints.cs`, check the advertised address and independent peer approval before `SendAsync`. Honor trusted origins even for anonymous and shared-secret peers. Enforce audience, application authorization, and any required client certificate before body access in `ReceiveAsync`. Apply HTTPS requirements in both directions. Require independent peer approval with `RequireAuthentication()` and for Basic, API key, bearer, or mTLS senders. Preserve envelope, scopes, deduplication, and local delivery. Respect remaining envelope lifetime. Bypass all chaos, redirects, and automatic POST replay. | ✅ | 2026-12-14 |
| TASK-065 | After TASK-064. In `src/Common.Utilities/Broadcasting/BroadcastModels.cs` and `BroadcastService.cs`, distinguish pre-dispatch credential failures on `BroadcastNodeDeliveryResult`. In `PublishAsync` skip `RecordDeliveryAsync` for these failures while counting the failed delivery. Set the local failure marker only in the sending process and ignore it on received data. Verify both a healthy peer and one with prior failures. | ✅ | 2026-12-14 |

### Implementation Phase 10

- GOAL-010: Expose feature status inside and outside the dashboard. Browsing, chart polling, and reading health must not acquire credentials or call partner APIs.
- Prerequisites: GOAL-008.
- Verification: TEST-010.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-066 | In `src/Common.Utilities/Certificates/CertificateMetrics.cs` implement `RecordAttempt` and `PublishStatus` through optional `IMetricsService`. Wire `WithMetrics()` and emit the twelve instruments in DEP-010. Record transition logs and durations per attempt, acquisitions per caller, leases until disposal, actual replacements, and first recoveries. Update gauges to zero on recovery. Keep generation changes distinct from failed or unchanged polls. | ✅ | 2026-12-14 |
| TASK-067 | In `src/Common.Utilities/AccessTokens/TokenTelemetry.cs`, implement `BeginAttempt` and `CompleteAttempt` plus the seven instruments in DEP-010. Correlate one start and completion per source attempt. Log joins and cancellations at Debug, acquisition, success, invalidation, and recovery at Information, rejection and usable fallback at Warning, and unusable failure at Error. Include trigger, safe reason, elapsed milliseconds, and known expiration. | ✅ | 2026-12-14 |
| TASK-068 | In `src/Common.Secrets/SecretTelemetry.cs`, implement `RecordOperation` for lookup, cache, management, seed, encryption, and maintenance outcomes. Use provider, operation, and outcome tags. Keep local cache age, last refresh, provider health, and known consumers in credential-free status. Record counts from metadata. Never enumerate values to update telemetry. | ✅ | 2026-12-14 |
| TASK-069 | In `src/Common.Utilities/Http/Clients/HttpClientStatusProvider.cs`, implement `RecordAttempt`, `CompleteRequest`, and `GetStatus`. Wire `WithMetrics()` and record totals, success rate, mean, p95, and status distribution. Separate logical totals, attempts, delays, throttling, breaker transitions, replays, recoveries, simulation type, and check results. Use `BoundedTimeSeries` and `SampleStatistics.NearestRank` for a separately bounded traffic window. Report sample coverage. Retain the latest 50 logical outcomes per client by default, independent of traffic calculations. | ✅ | 2026-12-14 |
| TASK-070 | In `src/Presentation.Web/Integrations/Dashboard/DashboardPageProvider.cs`, `DashboardEndpoints.cs`, and `Pages/Index.cshtml`, implement idempotent `WithDashboard`, `GetPages`, and `Map` for one `bdk` page and overview card. Render Certificates, Access Tokens, HTTP Clients, Diagnostics, and Health as routed remembered tabs under the configured group, including absent features. Keep the toolbar and navigation outside refreshed content. | ✅ | 2026-12-14 |
| TASK-071 | In `src/Presentation.Web/Dashboard/IntegrationOperationFilter.cs`, implement `InvokeAsync` following `CacheDashboardAuthorizationFilter`. Enforce group access on all routes, authentication, operation policy, antiforgery on POST, action eligibility, confirmations, no-store responses, and sanitized allowed and denied audits. Check before provider invocation. Exclude inputs and sensitive responses from `src/Presentation.Web/Profiling/Requests/RequestProfilingMetadataCapture.cs` and associated capture paths. | ✅ | 2026-12-14 |
| TASK-072 | After TASK-066, TASK-067, TASK-069, TASK-070, TASK-071. In `src/Presentation.Web/Integrations/Dashboard/Pages/Content.cshtml` and `src/Presentation.Web/Integrations/Dashboard/IntegrationActions.cs`, render the certificate counts, filtered unpaged list, UTC timeline, details, consumer links, renewal history, trust warnings, token states, HTTP summaries, and chaos indicators. Gate `Validate`, `Load`, `Reload`, `Reload all`, `Retry`, `Acquire`, `Renew`, `Invalidate`, and `Test connection` on `AllowOperations` and policy. Confirm batches and report every skipped or failed target. | ✅ | 2026-12-14 |
| TASK-073 | After TASK-068, TASK-071. In `src/Presentation.Web/Secrets/Dashboard/DashboardPageProvider.cs`, `DashboardEndpoints.cs`, and `Pages/Index.cshtml`, implement independent `GetPages` and `Map`. Page metadata via `ISecretService` with prefix filter, history, deleted names, partial lists, encryption counts, cache controls, and provider health. Check management policy for cache actions and explicit non-secret text display. Recheck current version and classification server-side. Require write switch and capability for mutations. Keep replacement inputs blank. Never offer purge or binary download. | ✅ | 2026-12-14 |
| TASK-074 | After TASK-072, TASK-073. In `src/Presentation.Web/Integrations/Dashboard/IntegrationLinks.cs` and `Pages/Diagnostics.cshtml`, implement `GetLinks` from declared references and available statuses. Authorize both ends. Preserve explicit deep links and independent filters. Use `createRefresher` for active charts only. Show current readiness and link provider health once. Keep Not configured, Disabled, Not tested, zero, and unavailable distinct. Dispose old charts on refresh. | ✅ | 2026-12-14 |

### Implementation Phase 11

- GOAL-011: Prove interoperability against the actual adapters, verify isolation during failures, and qualify the four managed stores at both specified scales.
- Prerequisites: GOAL-006, GOAL-007, GOAL-009, GOAL-010.
- Verification: TEST-011.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-075 | In `tests/Infrastructure.IntegrationTests/EntityFramework/Secrets/ShippingStartupTests.cs`, implement `StartTwoHostsAsync` with a delayed migrator, a paused seed pass, and the shipping chain. Count all pre-ready work, release the correct context, and verify one initial publication per host. Replace password and PFX in both orders. Exercise local, remote, and manual refresh through an existing client. | ✅ | 2026-12-14 |
| TASK-076 | In `tests/Presentation.UnitTests/Web/Integrations/ShippingTransportTests.cs`, implement `RotateDuringDispatchAsync` with a local TLS API and issuer. Use `src/Presentation.Web/IdentityProvider/FakeIdentityProviderEndpoints.cs` for the explicit form method. Repeat with direct endpoint and discovery, rotating CA roots and a bound client certificate. Run a concurrent broadcast sharing the same token while simulating an API rejection. Assert TEST-011. | ✅ | 2026-12-14 |
| TASK-077 | In `tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj`, link `tests/Shared/Secrets/SecretsScaleFixture.cs`. Implement `RunAsync` and concrete `SecretsScaleTests.cs` in the project's `EntityFramework/Secrets/` and `LiteDB/Secrets/` folders. Use isolated synthetic stores and `Category=SecretsScale`. Capture the eight result sets in TEST-011 with indexed access evidence under `artifacts/secrets/`. | ✅ | 2026-12-14 |
| TASK-078 | In `tests/Presentation.UnitTests/Web/Integrations/DisclosureTests.cs`, implement `AssertRedactedAsync` for sentinel text, binary, Base64, key material, headers, OAuth responses, and chaos bodies. Inspect nested results, exception strings, structured fields, audit, profiling, metric tags, health, HTML, and JSON. Repeat on errors and explicit management actions. Verify both themes, monochrome, narrow layout, keyboard access, and untrusted long identifiers in `DashboardRenderingTests.cs` in the same folder. | ✅ | 2026-12-14 |
| TASK-079 | In `tests/Common.UnitTests/Utilities/Integrations/FeatureIsolationTests.cs`, implement `BuildFeatureSubset` for all 16 subsets of the four integration features, including the empty host. Reverse registration order. Check identity, callback, and health counts. Compare successful and failed operations with metrics off, enabled, suspended, and throwing. Assert no accidental dependencies or duplicate subscriptions. | ✅ | 2026-12-14 |

### Implementation Phase 12

- GOAL-012: Publish independently usable feature guides and verify the assembled change against the solution, provider tests, and site build.
- Prerequisites: GOAL-011.
- Verification: TEST-012.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-080 | In `docs/common-secrets.md` document `AddSecrets`, all providers, `AllowSecretOperations`, bootstrap, configuration import overhead, exposure, indexing, seed permissions, encryption modes, retention, recovery, and re-encryption. In `docs/common-utilities-certificates.md` document `AddCertificates`, ownership, all sources, startup, selection, trust, rotation, adapter boundaries, readiness, and troubleshooting. | ✅ | 2026-12-14 |
| TASK-081 | In `docs/common-utilities-access-tokens.md` and `docs/common-utilities-http-clients.md` document `AddAccessTokens`, client credentials, issuer versus API trust, environment toggles, all three `Configure` overloads, authentication, replay limits, diagnostics, and chaos exclusions. In `docs/features-broadcasting.md` and `docs/features-notifications.md` document sender and receiver migration and managed SMTP authentication. Show the complete fictional shipping chain and separate standalone setups. | ✅ | 2026-12-14 |
| TASK-082 | After TASK-080, TASK-081. In `docs/features-presentation-dashboard.md` and `docs/features-metrics.md` document permissions, statuses, metrics, and units. Update `docs/INDEX.md`, `README.md`, and `mkdocs.yml`. Add canonical SVGs and entries in `docs/assets/features/catalog.json` per `docs/assets/features/README.md`. Embed navigation icons in `src/Presentation.Web/Presentation.Web.csproj` and map page keys in `src/Presentation.Web/Dashboard/DashboardFeatureIcons.cs`. Extend `tests/Presentation.UnitTests/Web/Dashboard/DashboardFeatureIconTests.cs`. | ✅ | 2026-12-14 |
| TASK-083 | After TASK-082. In `tests/Presentation.UnitTests/Web/Integrations/RegistrationExamplesTests.cs`, implement `BuildDocumentedHosts` using the published registrations. Verify all examples compile and check the documented defaults and metric names against runtime snapshots. Run TEST-012. Record commands, outcomes, and deferred environment checks in the implementation handoff. | ✅ | 2026-12-14 |

## 3. Alternatives

- **ALT-001** Four separate delivery plans would repeat the readiness, trust, and retry rules. A single dependency order keeps those boundaries testable while permitting independent feature releases.
- **ALT-002** Building all four features in series would delay token and HTTP work until every store passed its scale tests. The in-memory shipping test exercises their interfaces sooner.
- **ALT-003** Reusing the authenticated partner client for discovery or secret retrieval would allow recursive acquisition, credential disclosure to a different origin, and unintended simulation. Share transport primitives and isolate the request purpose.
- **ALT-004** A database read in configuration construction can deadlock startup when migrations run after host start. An empty initial provider supports delayed publication. Consumers that read configuration only once must use an earlier source.
- **ALT-005** Distributed invalidation and retaining multiple active broadcast secrets would complicate rollout and couple Secrets to Broadcasting. Per-host expiration and one active broadcast secret allow a documented mismatch window.

## 4. Dependencies

- **DEP-001** Use `global.json` SDK `10.0.404` with repository roll-forward, `net10.0`, `Directory.Build.props`, and `Directory.Packages.props`. Use `Microsoft.Extensions.Http.Resilience` 10.11.1, `Microsoft.Extensions.TimeProvider.Testing` 10.11.1, and `System.IdentityModel.Tokens.Jwt` 8.25.0 where used. Reference packages only in their consuming projects. Use the existing resilience package family without a direct Polly reference.
- **DEP-002** Use central `Azure.Core` 1.65.0 and `Azure.Identity` 1.21.0. For the new Azure project add central pins for [Azure.Security.KeyVault.Secrets 4.11.0](https://www.nuget.org/packages/Azure.Security.KeyVault.Secrets/4.11.0) and [Azure.Security.KeyVault.Certificates 4.8.0](https://www.nuget.org/packages/Azure.Security.KeyVault.Certificates/4.8.0). Verify restore and warnings as errors. Leave `Presentation.Configuration` vault import independent. Keep the existing `LiteDB` 6.0.0-prerelease.355 pin and disposable-data restriction.
- **DEP-003** Reuse `BackgroundWorkerService`, `CancellationDeadline`, `Debouncer`, and `TimeProvider`. Default certificate load timeout to 30 seconds. Retry from 5 seconds with exponential jitter capped at 5 minutes. Debounce file changes for 1 second. Poll file fallback, store, unpinned vault, and Secrets inputs every 15 minutes. Keep 64 completed reload attempts per name. Check dates hourly and on every acquisition. Use 30-day warning and 7-day critical thresholds.
- **DEP-004** With resilience enabled allow two transient retries on replayable GET and HEAD for network failure, attempt timeout, 408, 429, and 5xx. Apply exponential jitter, respect `Retry-After`, and skip delays that exhaust the deadline. Default to 30 seconds total and 10 seconds per attempt. Limit authentication replay to one bodyless GET or HEAD by default. Require explicit replay opt-in for other replayable requests and partner deduplication for write retries. Keep streaming requests single-use. A 403 or ordinary 401 consumes neither retry budget.

**DEP-005** Use this order for EF startup. `IDatabaseReadyService` is optional. Only the built host can establish its absence. Check `IsReady(name)` and `IsFaulted(name)` before store work. A timeout or fault never grants permission. Never queue a caller's failed write.

| State | Permitted work | Observable result and transition |
|---|---|---|
| Host under construction | Attach an empty configuration source. Resolve bootstrap settings from earlier configuration or code. | Zero context resolutions. Do not construct a second service provider. |
| Pending, wrong context, faulted, or timed out | Background initialization waits via `WaitForReadyAsync(name)` with host cancellation. Retry a faulted wait off the startup path with a delay. | Zero store connections and commands. Foreground operations return `SecretsNotReady`. No EF paths. Provider readiness Unhealthy. The correct ready signal releases initialization. |
| Ready, or no readiness service and existing schema | Validate the selected store. Missing schema or invalid configuration keeps it unavailable. | If seeds exist, enter Seeding. Otherwise publish the optional snapshot and open normal access. |
| Seeding | Only the built-in seed task may access the gated store. Check readiness for each batch. | External calls still see `SecretsNotReady`. Record failed entries individually. When the pass finishes, publish one snapshot and release normal access. A store fault blocks release. |
| Available | Allow scoped operations, health probe, optional reload, retention, and deferred certificate checks. | Leave unused on-demand names alone. A later fault blocks new database access. A failed configuration load removes EF paths until recovery. |

- **DEP-006** Use generated 64-bit `SecretId`, unique bounded `NormalizedName`, and version primary key `(SecretId, VersionNumber)`. Index `(ExpiresAtUtc, SecretId)`, `(RecoverUntilUtc, SecretId)`, and `(EncryptionKeyId, SecretId, VersionNumber)`. Filter null deadlines where supported. Use an opaque provider-bound and filter-bound name cursor. Seek directly past the last name. Retain the newest five versions including current, minimum one. Reserve deleted names for seven days by default. Reject recovery at the deadline even before cleanup.
- **DEP-007** Import active text only through `WithConfigurationProvider()`. Preserve the prefix and single hyphens. Map `Shipping--Carriers--0--ApiKey` to `Shipping:Carriers:0:ApiKey` and accept native colon paths. Preserve .NET source precedence. Import polling defaults off. Direct lookup keeps original names. Cache files, EF, and LiteDB for one minute and Key Vault for five minutes. Disable caching by default for other sources.
- **DEP-008** Keep UTF-8 text and PEM as text. Use Base64 at interchange for binary values, including `application/x-pkcs12` and `application/octet-stream`. Recognize PFX or the `file-encoding=base64` tag and decode once. Enforce the vault's 25 KB encoded limit. Persist `IsSecret` per version. Treat absent, untrusted, or malformed classification as sensitive.
- **DEP-009** Endpoint absent or blank disables checking even with `Enabled(true)`. With a configured endpoint default to enabled, manual, `DiagnosticsOnly`, GET, any 2xx, five seconds total, no redirects, no transient retries, no validator, and no latency threshold. Allow explicit status set, `Result` validator, and latency warning. Only enabled scheduled Optional or Required checks participate in readiness. Pending, slow, and stale are Degraded. Failure is Degraded for Optional and Unhealthy for Required. Staleness at two intervals cannot improve Unhealthy. Liveness is unchanged.
- **DEP-010** Use `Metrics.NormalizeName` on the `bdk` meter and let `IMetricsService` own node and run identity. Under `certificates_` publish `registered`, `missing`, `failed`, `expiring`, `critical`, `expired`, `loads`, `load_duration`, `rotations`, `reload_recoveries`, `acquisitions`, and `leases_current`. Under `access_tokens_` publish `requests`, `acquisitions`, `acquisition_duration`, `invalidations`, `rejections`, `retries`, and `recoveries`. Use millisecond histograms, state gauges, an up/down lease count, and event counters. Keep names, identifiers, origins, keys, payloads, and exception text out of tags.

## 5. Files

All paths in the task tables identify implementation targets. The following source anchors at `0b325f9df` locate the existing extension points. Resolve by symbol if line numbers move.

| ID | Existing file or new directory | Use |
|---|---|---|
| FILE-001 | `src/Common.Options/OptionsPatch.cs:93`, `src/Common.Options/OptionsConfigurationOverlay.cs`, `src/Common.Results/Errors/Error.cs`, `src/Common.Utilities/Integrations/` | Apply precedence, policy, sanitized failures, and chain checks. |
| FILE-002 | `src/Common.Secrets/`, `src/Common.Utilities/Certificates/`, `src/Common.Utilities/AccessTokens/`, `src/Common.Utilities/Http/` | Keep each service independently registered. Reuse `Http/CorrelationIdPropagationServiceCollectionExtensions.cs` for duplicate prevention. |
| FILE-003 | `src/Common.Abstractions/IDatabaseReadyService.cs`, `src/Infrastructure.EntityFramework/Database/DatabaseCreatorService.cs:60`, `src/Infrastructure.EntityFramework/Database/DatabaseMigratorService.cs:58`, `src/Application.Utilities/StartupTasks/StartupTasksService.cs:126` | Verify the signal name and avoid waiting for startup tasks before HTTPS binding. |
| FILE-004 | `src/Infrastructure.EntityFramework/Secrets/`, `src/Infrastructure.LiteDB/Secrets/`, `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsBuilderExtensions.cs`, `src/Common.Utilities/Security/EncryptionHelper.Keyed.cs:31` | Implement each managed provider and reuse native registration and keyed encryption. |
| FILE-005 | `src/Infrastructure.Azure/`, `bITdevKit.slnx:200`, `Directory.Packages.props`, `src/Presentation.Configuration/ConfigurationBuilderExtensions.cs:101` | Add the optional package and keep independent vault configuration working. |
| FILE-006 | `src/Common.Utilities/Metrics/MetricsService.cs:29`, `src/Common.Utilities/Metrics/MetricsFeatureNames.cs`, `src/Common.Utilities/Hosting/BackgroundWorkerService.cs:164`, `src/Common.Utilities/Diagnostics/BoundedTimeSeries.cs` | Reuse the current metrics controls, worker lifecycle, and history helpers. |
| FILE-007 | `src/Presentation.Web/Authentication/ServiceCollectionExtensions.cs:102`, `src/Application.Notifications/SmtpNotificationTransport.cs:37`, `src/Application.Notifications/NotificationsHealthCheck.cs:80` | Preserve framework validation and the SMTP provider interface. |
| FILE-008 | `src/Presentation.Web/Broadcasting/HttpBroadcastTransport.cs:27`, `src/Presentation.Web/Broadcasting/BroadcastingEndpoints.cs:65`, `src/Common.Utilities/Broadcasting/BroadcastService.cs:333` | Split sender and receiver and preserve reachability on local failure. |
| FILE-009 | `src/Presentation.Web.Messaging/Dashboard/Pages/Index.cshtml`, `src/Presentation.Web.Caching/Dashboard/CacheDashboardAuthorizationFilter.cs`, `src/Presentation.Web/Services/Dashboard/Pages/Content.cshtml` | Reuse remembered routes, authorization checks, and catalog dialogs. |
| FILE-010 | `tests/Shared/Metrics/MetricsStorageProviderContractTestsBase.cs`, `tests/Infrastructure.IntegrationTests/EntityFramework/Metrics/SqlServerMetricsStorageContractTests.cs`, `tests/Presentation.UnitTests/Web/Broadcasting/BroadcastingHttpTests.cs` | Follow existing shared contract, fixture, and two-node test patterns. |

## 6. Testing

Add `[Trait("IntegrationPhase", "01")]` to new tests for phase 1 and substitute the two-digit phase number for each later phase. Add the tests with their implementation tasks. Run each phase against the project or projects below. Use isolated databases and generated certificates. SQL Server and PostgreSQL use the Docker-backed `JobsTestEnvironmentFixture`. SQLite uses temporary files. LiteDB requires explicit prerelease acknowledgement and temporary files. Replace Azure clients with controlled test doubles.

| Test | Project under `tests/` | Required tests and pass criteria |
|---|---|---|
| TEST-001 | `Common.UnitTests` | In `Utilities/Integrations/IntegrationSettingsTests.cs` and `Utilities/Metrics/IntegrationMetricsTests.cs` test both registration orders, explicit false, independent client requirements, one sanitized error per conflict, independent parallel calls, actual recursion, and classification of all four families. |
| TEST-002 | `Common.UnitTests` | In `Secrets/SecretProviderTests.cs` test all local sources, absent versus empty, binary copies, stale non-secret classification, forbidden writes, unsupported capabilities, and a delayed read racing invalidation. Ten simultaneous reads make one provider call. Listing, cache eviction, and provider health read zero values. |
| TEST-003 | `Common.UnitTests` | In `Utilities/Certificates/CertificateProviderTests.cs` exercise every local source, encrypted PEM, mismatched key, pinned thumbprint, store-order ties, late timeout, both ownership modes, and cancellation of all waits. Ten leases share one load. At 30 days warn, at 7 days degrade, and at expiration refuse new leases. Unused on-demand and deferred loads are neutral. A pending background or initial load is Degraded. With no usable certificate, Required (default) reports Unhealthy and Optional reports Degraded. A failed replacement with a valid active lease degrades unless caused solely by an unavailable secret. After 65 reloads retain attempts 2 through 65. |
| TEST-004 | `Common.UnitTests` | In `Utilities/AccessTokens/AccessTokenProviderTests.cs` prove a fixed token cannot gain lifetime on restart. Test expiry, invalidation, backoff, disabled sources, ten callers sharing a renewal, and one cancelled wait. Unused, disabled, and naturally expired idle registrations are neutral. A failed renewal with a usable token is Degraded. An unusable failed token is Unhealthy for Required and Degraded for Optional. |
| TEST-005 | `Common.UnitTests` | In `Utilities/Http/ClientPipelineTests.cs` cover all three overloads, fluent precedence in both directions, conflicting headers, untrusted destinations, redirects, absent and existing resilience handlers, stable write keys, and streaming. Run all simulations and exclusions, overlapping rules, seed reproducibility, and cancellation. Two simulated 503s followed by 200 give one logical success, three attempts, two retries, one recovery, and zero partner failures. |
| TEST-006 | `Common.UnitTests`, `Infrastructure.IntegrationTests` | In `EntityFramework/Secrets/DatabaseGateTests.cs` count zero context resolutions, connection attempts, and commands for pending, wrong, timed-out, and faulted contexts on all three engines. Test shutdown, no readiness service, missing schema, seeds on and off, failed entries, collision removal, array binding, and one publication after seeding. In `Secrets/ManagedSecretContractTests.cs` run the same suite on all four stores. Assert one winner on stale writes, one initial seed across hosts on EF, versions 2 to 6 after six writes, restore as version 7, recovery deadlines, and two-worker cleanup. Test blank, malformed, missing, and historical keys, payload swaps, sensitivity tampering, restart, and idempotent re-encryption. |
| TEST-007 | `Infrastructure.UnitTests` | In `Azure/IntegrationSourceTests.cs` test all four identity choices, instance reuse, scope, cancellation, denied listing with successful direct read, no disabled mutation, metadata paging, delayed recovery, pinned certificate version, non-exportable key, Base64 limit, and zero credential fallback. Verify no local vault retention worker. |
| TEST-008 | `Common.UnitTests` | In `Utilities/Integrations/ShippingChainTests.cs` and `Utilities/Http/ExternalApiCheckTests.cs` verify exact issuer and origins, all OAuth methods, discovery expiry, trust separation, and lookup cycles. Exercise real and simulated 401s, concurrent and stale rejection, 403, one replay, and one deadline. Test blank, disabled, manual, and scheduled endpoints, authenticated and anonymous pools, validator, latency, outage, staleness, and recovery. No dispatch on a blocked secret. |
| TEST-009 | `Application.UnitTests`, `Presentation.UnitTests` | In `Notifications/ManagedSmtpTests.cs`, `Web/Integrations/CertificateAdapterTests.cs`, and `Web/Broadcasting/BroadcastingHttpTests.cs` observe the presented certificates on real connections before and after rotation. Test delayed loading of active and previous JWT certificates, revocation during loading, overlap expiry, unknown key IDs, and recovery after a failed reload. Verify Data Protection restart and custom SMTP provider preservation. Verify zero credential reads on notification health. Exercise two nodes on loopback and hosted names, blank and whitespace secrets, malformed and duplicate headers, mismatched rollout, rejected peer changes, denied bodies, and unchanged peer counters on local failure. |
| TEST-010 | `Common.UnitTests`, `Presentation.UnitTests` | In `Utilities/Integrations/TelemetryTests.cs` verify ten calls, one shared attempt, one timing, paired logs, one recovery, and gauges returning to zero. In `Web/Integrations/DashboardTests.cs` exercise either page alone and both under a custom root. Verify all five tabs, retained filters, 51 requests leaving 50 entries, complete traffic window, deep links, disabled dependencies, reader and manager matrix, antiforgery, audit, and zero operational calls on passive refresh. |
| TEST-011 | `Common.UnitTests`, `Infrastructure.IntegrationTests`, `Presentation.UnitTests` | Run TASK-075 through TASK-079. Two hosts see replacements at their respective refresh boundaries. No new request may send a retired token with a new certificate. Missing individual keys change diagnostics only. A provider outage affects global readiness once even with a warm cache. Verify independent expiration and issuer or partner failures remain visible. For each store at 10,000 and 100,000 names with five mixed versions, record p95, database calls, rows examined, memory, and index sizes for hits, misses, replacement, first and deep pages, history, expiry, and encryption batches. Reject selective scans, repeated prefix traversal, payload reads for metadata, orphan versions, and missing measurements. |
| TEST-012 | `Presentation.UnitTests` | In `Web/Integrations/RegistrationExamplesTests.cs` compile all registration forms, build each host, and compare defaults and instrument names. Run existing Dashboard, Broadcasting, Notifications, and Metrics regression tests and the release commands below. Require clean builds and zero failed tests. |

Run these commands from the repository root during implementation. For each gate pass the two-digit phase and the project names from the table to `run_integration_phase`. A missing test selection or skipped required fixture leaves that gate open. Review the TRX counts before marking the gate complete.

```bash
set -euo pipefail
dotnet restore bITdevKit.slnx
dotnet build bITdevKit.slnx --no-restore

run_integration_phase() {
    local phase="$1" project
    shift
    for project in "$@"; do
        dotnet test "tests/$project/$project.csproj" --no-restore \
            --filter "IntegrationPhase=$phase&Category!=SecretsScale" \
            --results-directory "$PWD/artifacts/integrations" \
            --logger "trx;LogFileName=$phase-$project.trx"
    done
}

run_integration_phase 01 Common.UnitTests
run_integration_phase 02 Common.UnitTests
run_integration_phase 03 Common.UnitTests
run_integration_phase 04 Common.UnitTests
run_integration_phase 05 Common.UnitTests
run_integration_phase 06 Common.UnitTests Infrastructure.IntegrationTests
run_integration_phase 07 Infrastructure.UnitTests
run_integration_phase 08 Common.UnitTests
run_integration_phase 09 Application.UnitTests Presentation.UnitTests
run_integration_phase 10 Common.UnitTests Presentation.UnitTests
run_integration_phase 11 Common.UnitTests Infrastructure.IntegrationTests Presentation.UnitTests
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-restore \
    --filter "Category=SecretsScale" \
    --results-directory "$PWD/artifacts/integrations" \
    --logger "trx;LogFileName=11-SecretsScale.trx"
run_integration_phase 12 Presentation.UnitTests
```

For TEST-012, regenerate the icon catalog before compiling the updated web project. Run the release checks sequentially. The Pages build requires PowerShell and Docker.

```bash
set -euo pipefail
node docs/assets/features/build-catalog.mjs
node docs/assets/features/build-catalog.mjs --check
dotnet build bITdevKit.slnx --no-restore
for project in Common.UnitTests Application.UnitTests Presentation.UnitTests; do
    dotnet test "tests/$project/$project.csproj" --no-build \
        --filter "FullyQualifiedName~Broadcasting|FullyQualifiedName~Notifications|FullyQualifiedName~Metrics|FullyQualifiedName~Dashboard"
done
node --test tests/Presentation.UnitTests/Web/Dashboard/dashboard-refresher.test.cjs
pwsh -File ./docs/site/scripts/build-pages.ps1
git diff --check
git diff --cached --check
```

### Verification on 2026-12-14

- The solution restore and build above passed with zero build warnings and errors.
- All 460 tests selected across the 12 phases passed with no skips. All eight separate `SecretsScale` cases passed on SQL Server, PostgreSQL, SQLite, and LiteDB. The reports in `artifacts/secrets/` cover 64 workloads at 10,000 and 100,000 names per store. The SQLite deep page used 973 virtual machine steps and zero full-scan steps at both sizes.
- The regression filter passed 1,418 tests, including 123 covered by the phase filters. Together the two selections passed 1,755 distinct tests. Three existing metrics storage proofs and the incident browser fixture were skipped because their opt-in settings were off.
- All 10 dashboard JavaScript tests passed. The catalog check verified 207 icons. All 27 C# snippets in the four feature guides and three authentication examples in the Broadcasting and Notifications guides compiled with their example host context.
- The Pages build and API index regression passed. All 672 local links, anchors, and images checked across the eight rendered guides resolved. The build reported existing XML documentation warnings and a link warning in the dashboard assets README.
- One two-host test reached its startup timeout under heavy load. Two subsequent runs passed without changing the timeout. A storage dashboard test observed two of three expected profiling records under load. It passed in isolation and in the full Presentation regression rerun without changes.
- The Azure tests used controlled SDK clients. Live Azure credentials and a deployed vault were outside the test environment. Key Vault supports a revision precheck but cannot guarantee atomic create-only writes, so the dashboard disables that operation for this provider.

### JWT verification follow-up

The new tests reproduced blocking reads of both the active and historical certificate before the fix. After the change, 146 distinct tests passed with no skips. The 136 Presentation cases included all 17 certificate adapter tests and eight focused Broadcasting checks. Seven HTTP tests and three encryption tests covering SQL Server, PostgreSQL, and SQLite also passed.

## 7. Risks & Assumptions

- **RISK-001** A mandatory server certificate stored behind the same host's post-start migration cannot unblock binding. Require an independent bootstrap source for that binding. Test an immediate sanitized failure instead of an indefinite wait.
- **RISK-002** Changing a stored credential and publishing configuration are separate operations. Invalidate before returning, report publication failure independently, and test that a retry of publication creates no extra secret version.
- **RISK-003** Connection reuse can present an old identity or send a client certificate on an anonymous check. Pool by trust and identity generation, then test on the wire while an old response remains open.
- **RISK-004** A changed root or token rejection can race an in-flight response. Compare the captured generation immediately before publication, dispatch, or invalidation. Exercise both completion orders.
- **RISK-005** Imported EF text is readable through `IConfiguration`. Keep import opt-in, apply prefix filtering before reading values, and exclude imported paths from DevKit dumps. Supply connection and encryption keys through an earlier source.
- **RISK-006** A failed lookup can otherwise inflate health failures for every consumer. Preserve a blocked-dependency reason separately from issuer or endpoint outcomes. Test that the single provider check never masks an unrelated failure.
- **RISK-007** Renaming the combined Broadcasting authentication interface affects custom implementations. Migrate call sites and include before-and-after sender and receiver examples in the same delivery. Keep the existing wire format.
- **ASSUMPTION-001** Use one shared delivery schedule. A phase dependency orders implementation and tests. It does not force the application to install the other features.
- **ASSUMPTION-002** For limits left open by the specs, start with 1,024 secret entries and 16 MiB per host, a five-second Secrets probe timeout, 64 recent token attempts per name, and a 15-minute HTTP traffic window. Cap retained duration samples at 10,000 per client and mark partial coverage. Treat these as proposed limits. Verify behavior at each bound.
- **ASSUMPTION-003** Following review, the feature contracts use per-registration transport, credential and storage settings. No host-wide security mode applies.

## 8. Related Specifications / Further Reading

| Specification | Scope and implementation phases |
|---|---|
| [Secrets](../docs/specs/spec-common-utilities-secrets.md) | Provider selection and lifecycle, managed stores, EF startup, vault, and Secrets page. Phases 2, 6, 7, 8, 10, and 11. |
| [Certificates](../docs/specs/spec-common-utilities-certificates.md) | Named sources, validation, ownership, rotation, trust, and host integrations. Phases 3, 7, 8, 9, 10, and 11. |
| [AccessTokens](../docs/specs/spec-common-utilities-access-tokens.md) | Application identities, shared authentication rules, acquisition, binding, Broadcasting, and the Integrations page. Phases 1, 4, 7, 8, 9, 10, and 11. |
| [HTTP Clients](../docs/specs/spec-common-utilities-http-clients.md) | Registration, authentication composition, health endpoints, resilience, idempotency, and chaos. Phases 5, 8, 9, 10, and 11. |

- [Architecture boundaries](../docs/adr/0001-clean-onion-architecture.md) and [module isolation](../docs/adr/0003-modular-monolith-architecture.md) govern package dependencies.
- [Code-first migrations](../docs/adr/0007-entity-framework-core-code-first-migrations.md) and [indexed paging](../docs/adr/0036-keyset-and-filtered-indexes-for-ef-documents.md) govern the managed EF store.
- [Options builders](../docs/common-options-builders.md), [Results](../docs/features-results.md), and [Metrics](../docs/features-metrics.md) define existing extension points.
- [Broadcasting](../docs/specs/spec-common-utilities-broadcasting.md), [Notifications](../docs/features-notifications.md), and [Dashboard](../docs/features-presentation-dashboard.md) describe the host integrations.
