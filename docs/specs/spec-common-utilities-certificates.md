---
created: 2026-12-13
status: draft
---

# Certificates in Common.Utilities

DevKit customers register the X.509 certificates their applications expect. Consumers request a certificate by name. Operators can see missing certificates, load failures, failed replacements, and upcoming expirations. No existing DevKit consumer needs migration.

This draft records the agreed v1 behavior. API names and instrument names are proposals. Implementation and customer documentation are deferred.

## Scope and dependencies

`Common.Utilities` owns registration, named lookup, local sources, validation, caching, leases, and status reporting. Keep the provider usable in a worker or console host without ASP.NET Core or an Azure SDK. Reuse `Common.Results`, the [options builder conventions](../common-options-builders.md), and `TimeProvider` for date checks.

Each integration is opt-in. Adapters resolve the registered name and manage the lease for the full lifetime of the object that uses the certificate.

| Package | v1 responsibility |
| --- | --- |
| `Common.Utilities` | Attach a client certificate to a named or typed `HttpClient`. Provide status snapshots, structured logs, metrics, and an aggregate health check. |
| `Presentation.Web` | Select a Kestrel HTTPS certificate, validate JWT signatures, supply JWT signing credentials, protect Data Protection keys, and render the Certificates dashboard. |
| `Application.Notifications` | Supply a client certificate to the SMTP transport. |
| `Infrastructure.Azure.KeyVault` | Load certificates from Azure Key Vault in a separate optional package. |

Certificate lifecycle reporting excludes `INotifier`. Do not register a notifier, publish lifecycle messages, or introduce a dependency from `Common.Utilities` to an application notification service. The SMTP integration remains in scope as a certificate consumer. File and configuration change signals remain local reload triggers.

## Named registrations

As a module author, I want to declare a certificate by purpose so that deployments can choose a source without changing my code.

- Combine repeated `AddCertificates` calls into one host registry. Support fluent registration, configuration, and a combination of the two.
- Compare logical names with `StringComparer.OrdinalIgnoreCase` across modules, configuration, and lookups. Each name has one cache entry, one status record, and one dashboard row.
- Merge compatible requirements from all modules. An explicit configuration override can replace source settings declared in code. It cannot weaken requirements declared in code or required by an integration.
- Reject conflicting source declarations at the same precedence during startup, before loading certificates. Report the logical name and the conflict without exposing credentials or source settings. Module registration order must never select the source.
- Keep the registration visible even when the source has never yielded a certificate. An unknown name cannot create a registration or trigger an ad hoc load.
- Apply the same validation, status reporting, and expiration monitoring to all eight sources.

Verify both module registration orders. If one module requires a private key for `partner-api` and another requires client authentication for `Partner-API`, the configured source must satisfy both requirements. If the two modules specify different files for that name, startup must fail before either file is read.

### Certificate sources

| Source | Proposed builder method | Input |
| --- | --- | --- |
| File | `FromFile` | PFX, P12, CER, CRT, or DER file |
| PEM | `FromPemFile` | PEM certificate and an optional separate private key file |
| Operating system store | `FromStore` | Store name, location, and a thumbprint or subject |
| Configuration | `FromConfiguration` | A setting containing Base64 certificate data or PEM text |
| In memory | `FromCertificate` | An existing `X509Certificate2` |
| Factory | `FromFactory` | An asynchronous loader with access to dependency injection |
| Azure Key Vault | `FromAzureKeyVault` | Vault, certificate name, and optional version |
| Custom provider | `FromProvider<TProvider>` | An application-defined source implementation |

Keep configuration of the registration separate from configuration as a data source. For example, code can require a client certificate named `partner-api` while the host's `Certificates` section supplies its file path and a password reference. A configuration-only registration can also point to a setting that holds the certificate itself.

### Store selection during renewal

For a subject lookup, apply the registration's [validation requirements](#validation) to every matching certificate before selection. Report **Missing** if the subject has no matches. If all matches fail validation, report **Failed** with the validation reasons.

| Selection mode | Behavior when multiple certificates qualify |
| --- | --- |
| `PreferNewestValid()` (default) | Select the certificate with the latest `NotBefore` in UTC. Report an ambiguous match if several candidates share that latest value. |
| `RequireUnique()` (opt-in) | Report an ambiguous match. |

Both modes select the sole eligible certificate. Never break ties by store enumeration order. A thumbprint lookup stays pinned to that thumbprint. On ambiguity, apply the [failure policy](#failure-policies) for an initial load or the [failed reload policy](#failed-reloads-and-recovery) for a replacement.

Test overlapping certificates in both enumeration orders. Verify that omitting the selection mode produces the same result as `PreferNewestValid()`. A future-dated renewal must leave the existing certificate active. Once the renewal qualifies, the default mode selects it on the next check if it has the latest `NotBefore`. With `RequireUnique()`, the same overlap produces an ambiguous match. Verify that an unresolved tie cannot rotate the active certificate.

## Credentials and loading

As an application operator, I want to replace a secret independently of application code and diagnose a failure without disclosing the secret.

- Support passwordless loading, a configuration key, an asynchronous resolver with dependency injection, and a direct value supplied in code. Reject inline password values in certificate configuration.
- Resolve the password on every load and reload. A missing referenced value is a distinct failure. Never retry that case as a passwordless load.
- Report an incorrect password when the source identifies it. Preserve an ambiguous import failure as a load failure. The [.NET encrypted PEM loader](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.x509certificates.x509certificate2.createfromencryptedpem?view=net-10.0) can throw the same exception for malformed data, mismatched keys, and wrong passwords.
- Support managed identity and injected credentials for Key Vault. Allow a certificate name and an optional version. A public certificate alone cannot satisfy a private key requirement.
- Exclude secrets, private keys, raw certificate data, and unsanitized provider errors from diagnostic results, exceptions, logs, health reports, and dashboard responses. Test this with recognizable synthetic values in a failing source.

## Initial loading

As a host developer, I want to control when each registration first contacts its source so that a rarely used integration can defer its work.

| Mode | First load and validation |
| --- | --- |
| `OnStartup` (default) | Await the check before accepting requests. Apply the registration's failure policy to the outcome. |
| `InBackground` | Begin after the host starts. |
| `OnDemand` | Begin on the first consumer request or an authorized dashboard **Load** action. |

- Always check `FailOnStartup` registrations and mandatory Kestrel HTTPS certificates before accepting requests, even when a later mode was requested. The [StartupTasks service](../../src/Application.Utilities/StartupTasks/StartupTasksService.cs) waits for `ApplicationStarted`, so these checks need an earlier hosting lifecycle hook in `Common.Utilities`.
- Share a single load per name across concurrent requests and a background load. Cache the validated certificate. Verify that concurrent callers invoke the source once and receive independent leases.
- Apply a configurable timeout to each load. A timeout ends the attempt with a structured failure. A late result cannot replace a newer certificate.
- Report **Not loaded**, **Loading**, **Loaded**, or **Failed** for the initial attempt. Apply the [readiness rules](#readiness-during-initial-loading) until the check finishes. Reading the dashboard or health check must leave an unused `OnDemand` source untouched.

## Acquisition and replacement

As a caller, I want to keep using a certificate for one operation even if the host replaces it concurrently.

- `ICertificateProvider.GetAsync(name, cancellationToken)` returns a DevKit `Result<CertificateLease>` on completion. The `GetRequiredAsync` extension returns the lease or throws on failure.
- A successful lease exposes `Name`, `Certificate` as an `X509Certificate2`, `Thumbprint`, `ExpiresAt`, `HasPrivateKey`, and `Source`. The caller disposes the lease.
- The provider owns its cache. After replacement, new acquisitions see the replacement. Existing leases continue to refer to the prior certificate.
- Verify with two concurrent leases that disposing one cannot invalidate the other. Release the retired provider-owned certificate after its last lease ends.

### Integration acceptance checks

Use the same registration for direct lookup and each relevant adapter. Exercise a successful operation, an unavailable certificate, and a replacement. A successful provider lookup alone does not demonstrate that an adapter used the expected certificate.

| Consumer | Observable result |
| --- | --- |
| `HttpClient` | A test server sees the configured client certificate for the selected client. An unrelated client receives no certificate from this registration. |
| Kestrel | A new HTTPS connection presents the configured server certificate. A required binding fails to start if the certificate is unusable. |
| JWT validation | A token signed with the configured key passes signature verification. A token signed with an unrelated key fails. Issuer, audience, and lifetime checks remain effective. |
| JWT signing | A token signed with the active private key verifies with the matching public key. A public-only registration cannot sign. |
| Data Protection | Protect new keys with the active certificate. After a restart, recover a previously protected key with the explicitly registered historical certificate. |
| SMTP | The selected mail transport presents the registered client certificate. It never authenticates without the certificate when acquisition fails. |
| Health checks | Aggregate the same per-name states as the status provider without loading a certificate. |
| Dashboard | Show each registration, including missing and unused entries, and route authorized operations through the same provider. |

## Validation

As a developer, I want to know whether a certificate can serve the intended operation before I use it.

- Check validity at acquisition, including cache hits. Reject expired and future-dated certificates for ordinary use. An approaching expiration produces a warning.
- Enforce applicable key usage and extended key usage restrictions and any required private key. Preserve the framework's own validation.
- Support optional checks for chain trust, revocation, subject, issuer, thumbprint, and customer rules. Report each failed check separately on the dashboard.
- Allow explicitly designated historical certificates to decrypt existing Data Protection keys. Keep them out of general lookup for new operations. Test that historical decryption cannot enable new signing or encryption.

### Expiration monitoring

As an operator, I need advance notice of each renewal deadline, including certificates that see no traffic.

- Use the host's `TimeProvider` and UTC timestamps. Evaluate on load, on every acquisition, and hourly for known certificates, even with automatic reloading disabled. Do not fetch a source solely to calculate remaining time.
- Apply `WarnBeforeExpiration` and `CriticalBeforeExpiration` globally with per-registration overrides. The defaults are 30 days and 7 days respectively. Use the exact time remaining before rounding for display.
- Test just before, exactly at, and just after the warning, critical, and expiration boundaries. Check the start of validity separately. Unchecked registrations have no known validity status.
- Show the exact UTC expiration and remaining time. Record one warning on entry to each warning or critical state and one error on entry to each invalid date state. Concurrent lookups and monitoring ticks must not repeat a transition log.
- Move each registration between mutually exclusive expiration gauges. A healthy date status cannot override an unrelated failure or degraded reload. Verify that a replacement clears the prior certificate's expiration state.

| Default time window | Status | Health contribution | Log on entering the state |
| --- | --- | --- | --- |
| Before the validity period starts | Not yet valid | Apply the [failure policy](#failure-policies) | Error |
| More than 30 days left | Valid | Healthy | None |
| More than 7 days and at most 30 days left | Expiring soon | Healthy | Warning |
| More than zero and at most 7 days left | Critical | Degraded | Warning |
| At or past expiration | Expired | Apply the [failure policy](#failure-policies) | Error |

## Failure policies

As an operator, I want to decide which certificate failures prevent startup so that unrelated operations can stay available when a dependency fails.

| Policy | When no usable certificate is available at startup | Certificate health check |
| --- | --- | --- |
| `Required` (default) | Allow the host to start. Reject dependent operations. | `Unhealthy` |
| `Optional` | Allow the host to start. Reject dependent operations. | `Degraded` |
| `FailOnStartup` | Fail host startup with a diagnostic identifying the registration and reason. | No running host to report health |

- Exercise each policy with a missing source, an unreadable certificate, and a validation failure. Verify that omitting the policy has the same effect as `Required()`.
- Return a structured error for a failed acquisition. Distinguish an unknown name, missing certificate, load failure, and failed validation. Show the registration and safe reason on the dashboard while the host runs.
- Never skip authentication, select an unrelated certificate, or downgrade the transport. Verify that an unavailable optional client certificate prevents the request from being sent.
- A mandatory Kestrel HTTPS binding without a usable server certificate prevents startup under every policy.

## Rotation

As an operator, I want to replace a certificate at its registered source while the host continues serving other requests.

- Enable automatic reload by default for sources that support it. Watch certificate and key files with a periodic fallback. Check the operating system store and unpinned Key Vault registrations every 15 minutes. Subscribe to configuration change notifications when available. Allow polling or notifications for factories and custom providers. An existing in-memory instance has no replacement source.
- Respect explicit thumbprints and vault versions on every lookup. Keep automatic checks from triggering an unused `OnDemand` registration. Disabling automatic reload leaves expiration monitoring active.
- Support `ReloadOnChange()`, `ReloadEvery(interval)`, and `DisableAutoReload()` per registration. Expose `ReloadAsync(name, cancellationToken)` and `ReloadAllAsync(cancellationToken)` for explicit requests. The batch skips fixed in-memory instances and unused on-demand registrations. Return an outcome for each name, including skipped names.
- Combine overlapping work per name and debounce bursts of file events. Reuse the [background worker](../../src/Common.Utilities/Hosting/BackgroundWorkerService.cs) and [debouncer](../../src/Common.Utilities/Resiliancy/Debouncer.cs) where applicable.
- Resolve credentials again, load the candidate, and validate it before an atomic swap. New leases use the replacement. Integrations that can change certificates at runtime adopt it when they next select a certificate. Do not interrupt existing leases or connections.
- Track the last attempt, its outcome, the last actual replacement, and the most recent failure separately. Test that unchanged polls, failed checks, and repeated notifications for one replacement cannot inflate the rotation count.

### Failed reloads and recovery

As an operator, I need to see a failed replacement even when the previous certificate still serves requests.

- If the source is unavailable or the replacement fails to load or validate, report the failed attempt. By default, continue issuing leases for the previous certificate only while it satisfies the current requirements. Report `Degraded` while serving it. Show the active certificate and the failed attempt separately on the dashboard.
- With `FailOnReloadError()`, reject new acquisitions after a failed reload until a subsequent check succeeds. Keep outstanding leases valid for their existing operations.
- Reject new ordinary acquisitions immediately if the current certificate expires or its revocation becomes known, even between retries. When no usable certificate remains, apply the [failure policy](#failure-policies). A historical decryption policy does not restore ordinary access.
- Retry automatic reloads with configurable exponential backoff. A successful validated check resets the backoff and clears the reload failure. Recompute health from the remaining conditions. Preserve the prior failure for diagnostics.
- Test two failed reloads followed by a successful check of the original certificate. Expect two failure outcomes, one recovery, and zero rotations. Repeat with a valid replacement and expect one rotation. Verify both policies with a controlled clock that crosses expiration before the next retry.

## Monitoring without a dashboard

As a worker service owner, I want to inspect certificate availability and monitor renewal deadlines without adding a web host.

| Contract | Behavior |
| --- | --- |
| `ILogger<T>` | Write structured entries on first load, failure transitions, replacement, recovery, and changes in date status. Include the logical name, source kind, operation, outcome, and a safe reason code where applicable. Log normal operations at Information, recoverable issues at Warning, and failures at Error. Use the [expiration levels](#expiration-monitoring) for date changes. |
| `IMetricsService` | `WithMetrics()` enables the [certificate instruments](#metrics) when the host supplies DevKit Metrics. |
| `IHealthCheck` | `WithHealthChecks()` contributes one aggregate check named `Certificates` tagged `ready` and `certificates`. Follow the [worker health registration](../../src/Common.Utilities/Hosting/BackgroundWorkerServiceCollectionExtensions.cs) for idempotent composition. |
| `ICertificateStatusProvider` | Register with `AddCertificates`. Expose all snapshots through `GetAll()` and a `Result<CertificateStatus>` through `GetStatus(name)`. An unknown name returns a lookup error. A registered missing certificate returns its status successfully. |

Keep the following behavior consistent across the provider, logs, health checks, and dashboard.

- Use the same immutable status data for the dashboard, health aggregation, and programmatic inspection. Separate load state, date validity, current availability, and last reload outcome. Record times as UTC `DateTimeOffset` values. Leave unobserved values absent. Never include a lease, live certificate, secret resolver, or source settings in a snapshot.
- Reading status cannot start a load, increment acquisition metrics, or reset a retry delay. Verify that multiple registrations and repeated health checks leave an unused on-demand source untouched.
- Combine the failure policy, date status, and reload outcome. Return the worst applicable health in the order `Unhealthy`, `Degraded`, `Healthy`. Include aggregate counts and keep individual identities and error details out of probe responses.
- Test a generic host with the dashboard, notifier, and metrics service absent. Add the health and metrics integrations independently. Verify that lifecycle logs and snapshots remain available and an instrumentation failure never changes the result of a certificate operation.

### Readiness during initial loading

| State | Contribution to readiness |
| --- | --- |
| Unused `OnDemand` registration | Neutral. Exclude it from severity aggregation until the first load starts. |
| `InBackground` registration waiting for its first check | `Degraded` |
| First load in progress, including the first use of an `OnDemand` registration | `Degraded` |
| First check completed or timed out | Apply the [failure policy](#failure-policies) and [expiration thresholds](#expiration-monitoring). |

Report unused on-demand registrations and pending initial checks as separate counts. Keep both visible on the dashboard. Neither state counts as missing, failed, or validated. A probe reads the snapshot without starting a load or waiting for one to finish. A subsequent reload follows the [reload policy](#failed-reloads-and-recovery).

Verify that repeated probes leave an unused on-demand registration untouched. Hold its first load open and verify `Degraded`, then complete it with a valid certificate outside the critical window and verify `Healthy`. Repeat with a missing required certificate and verify `Unhealthy`. An existing `Unhealthy` result for another registration must remain visible throughout a pending load.

## Metrics

As an operator, I want to detect failures and approaching expirations without opening the dashboard.

Use the optional [`IMetricsService`](../../src/Common.Utilities/Metrics/MetricsService.cs) and the existing `bdk` meter. Do not require a metrics endpoint, dashboard, or exporter.

| Proposed instrument | Type | Meaning per host |
| --- | --- | --- |
| `certificates_registered` | Gauge | Registered names, including unused on-demand registrations |
| `certificates_missing` | Gauge | Names whose latest source check found no certificate |
| `certificates_failed` | Gauge | Names whose latest source check failed to load or validate a certificate, excluding missing sources |
| `certificates_expiring` | Gauge | Certificates in the Expiring soon window, excluding critical certificates |
| `certificates_critical` | Gauge | Certificates in the Critical window that have yet to expire |
| `certificates_expired` | Gauge | Names whose current certificate has expired |
| `certificates_loads` | Counter | Completed source attempts by operation, source kind, and outcome |
| `certificates_load_duration` | Histogram | Milliseconds per attempt, including validation, with the same tags as `certificates_loads` |
| `certificates_rotations` | Counter | Successful replacements of a previously loaded certificate |
| `certificates_reload_recoveries` | Counter | First successful check after one or more failed reloads for a registration |
| `certificates_acquisitions` | Counter | Consumer requests by outcome, including cache hits |
| `certificates_leases_current` | Up/down counter | Outstanding leases, including leases for retired certificates |

- Count each completed source attempt once and record its duration in milliseconds, including timeouts and validation failures. Tag attempts with operation, source kind, and outcome. Count recovery once on the first successful check after a failed reload. Count a rotation only when a different certificate becomes active.
- Count acquisitions per caller. Test that ten callers sharing a successful first load produce one load, ten successful acquisitions, and ten active leases before disposal. The active count returns to zero after disposal.
- Update aggregate status gauges from the registry on state changes and expiration checks, even when automatic reload is disabled. Publish zero after recovery. Collecting metrics must never read a certificate source or trigger a load.
- Use bounded tag values. Never include requested names, subject names, issuers, thumbprints, serial numbers, paths, vault identifiers, secrets, or exception messages. Verify that unknown names cannot create new series.
- Verify identical acquisition, replacement, and failure behavior with metrics enabled, disabled, or unavailable. Use a meter listener and a controlled clock to test counts, units, and expiry transitions.

## Certificates dashboard

As an operator, I need to distinguish unavailable certificates from failed replacement attempts so that I can tell which integrations still work.

Use the [Services catalog and detail dialog](../../src/Presentation.Web/Services/Dashboard/Pages/Content.cshtml) and the [Health availability states](../../src/Presentation.Web/Health/Dashboard/Pages/Content.cshtml) as references. Register the page and a compact overview card in the `bdk` group in `Presentation.Web`. Build paths under the configured dashboard group. Apply its access rules to the full page, card, fragments, and detail routes.

- Read a safe status snapshot for this host. Do not acquire leases, trigger source I/O, or change usage counters on a page refresh. Distinguish an unavailable provider, an empty registry, no matching rows, and registrations awaiting their first load.
- Show seven counts for the selected registrations. Use **Registered**, **Valid**, **Expiring soon**, **Critical**, **Expired**, **Missing**, and **Failed**. A missing source has its own count. An unused registration contributes only to **Registered**.
- List each matching name, source kind, status, remaining time, private key presence, and last reload time and outcome. Show all matches without paging. Filter by name, status, source kind, and failure policy. Show unavailable registrations first, then failed reloads and approaching expirations. Break ties by expiration and name.
- Keep current validity and the last attempt separate. Include a still-valid certificate with a failed reload in both relevant counts. State the filter scope of the summary and show unknown fields as unavailable. Draw a timeline for known expiration dates with text equivalents. Use the registration's effective thresholds.
- Reuse the shared refresher, filter controls, dialogs, and chart helpers. Preserve filters and selection across refreshes. Expose keyboard-accessible copy actions for public identifiers and links to available Health and Metrics pages. Keep a bounded recent reload history per name. Show declared integration consumers separately from measured lease activity.
- Test missing and failed first loads, an unused on-demand registration, an active certificate with a failed replacement, and a recovered registration. Verify safe rendering of long and untrusted values, custom dashboard paths, narrow layouts, theme changes, and denied access. Never send raw certificate material, secrets, full source paths, or private source settings to the browser.

### Detail dialog

| Section | Fields |
| --- | --- |
| Identity | Subject, issuer, serial number, thumbprint, and subject alternative names |
| Validity | Start and expiration in UTC, remaining time, and effective warning and critical thresholds |
| Cryptography | Key algorithm and size, signature algorithm, key usage, and extended key usage |
| Registration | Name, source kind, loading mode, failure policy, and reload settings |
| Validation | Each check and its result, including individual failure reasons |
| Lifecycle | Last load, last replacement, next scheduled check when applicable, and recent reload history |
| Usage | Active leases, acquisition count, and integrations configured to use the name |
| Diagnostics | Sanitized errors and recovery details |

### Operational actions

As an authorized operator, I want to retry a corrected deployment without restarting the host.

- Keep the dashboard read-only by default. Readers can refresh the snapshot and copy public identifiers. Put `WithDashboard` in `Presentation.Web`. Require both `AllowOperations()` and a configured authorization policy for operational access.
- Enforce authentication, the configured policy, and antiforgery validation on the server for every operational POST. Follow the [Caching dashboard filter](../../src/Presentation.Web.Caching/Dashboard/CacheDashboardAuthorizationFilter.cs). A direct request without permission or a valid token must not invoke the provider, even if the dashboard allows anonymous reads.
- Route **Validate**, **Load**, **Reload**, **Reload all**, and **Retry** through the provider. Enforce action eligibility on the server. Accept registered names only. Validation checks the loaded certificate without fetching a replacement. Load starts the first check of an unused on-demand registration. Reload reads the registered source again. Retry bypasses the pending delay after a failure and shares an in-progress attempt.
- Confirm **Reload all** before execution. Show eligible names and report individual outcomes, including skipped and failed registrations. The action applies to the host receiving the request. Preserve the active filters when refreshing the results.
- Audit operational requests with a structured action, actor reference, target, time, outcome, and correlation ID. Exclude credentials, submitted tokens, and sensitive source settings. Test denied and successful operations, failed retries, and mixed batch outcomes. Do not expose certificate upload, deletion, export, or editing of registrations or credentials.

## Acceptance criteria for implementation

Use generated test certificates and a controlled clock. Exercise all eight sources with valid, missing, and invalid inputs where applicable. Cover encrypted PEM and PFX imports, a separate mismatched key, ambiguous store selection, pinned vault versions, and non-exportable keys. Use isolated store fixtures and a test double for the vault client.

Test host startup, actual adapter behavior, status reporting, and authorized dashboard operations separately from provider unit tests. Verify rotation with outstanding leases and with a failed reload followed by recovery. Check all diagnostic channels for secret leakage.

During implementation, cover the agreed behavior in the customer feature documentation, including the registration API, sources, integrations, failure policies, rotation, monitoring, dashboard, and troubleshooting. Verify examples, defaults, and instrument names against the shipping APIs.
