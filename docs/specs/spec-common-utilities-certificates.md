---
created: 2026-12-13
status: implemented
---

# Certificates in Common.Utilities

DevKit customers register the X.509 certificates their applications expect. Consumers request a certificate by name. Operators can see missing certificates, load failures, failed replacements, and upcoming expirations. No existing DevKit consumer needs to register a certificate.

The [Certificates guide](../common-utilities-certificates.md) covers registration, validation, rotation, and host integrations. The [metrics guide](../features-metrics.md) lists the instruments and units.

## Scope and dependencies

`Common.Utilities` owns registration, named lookup, local sources, validation, caching, leases, and status reporting. Keep the provider usable in a worker or console host without ASP.NET Core or an Azure SDK. Reuse `Common.Results`, the [options builder conventions](../common-options-builders.md), and `TimeProvider` for date checks.

Each integration is opt-in. Adapters resolve the registered name and manage the lease for the full lifetime of the object that uses the certificate. See [HTTP Clients](spec-common-utilities-http-clients.md) for outbound client configuration and diagnostics.

| Package | v1 responsibility |
| --- | --- |
| `Common.Utilities` | Attach a client certificate to a named or typed `HttpClient`. Provide status snapshots, structured logs, metrics, and an aggregate health check. |
| `Common.Secrets` | Supply certificate bytes and passwords by name. Notify certificate consumers after a change or when the store becomes ready. |
| `Presentation.Web` | Select a Kestrel HTTPS certificate, validate JWT signatures, supply JWT signing credentials, protect Data Protection keys, and contribute the Certificates tab to the Integrations dashboard. |
| `Application.Notifications` | Supply a client certificate to the SMTP transport. |
| `Infrastructure.Azure` | Share Azure credential options across Key Vault certificates, Key Vault secrets, and token acquisition in one optional package. Applications can enable each feature independently. |

Certificates and AccessTokens work independently. When an application needs a certificate to sign an OAuth client assertion or authenticate to a token endpoint with mutual TLS, AccessTokens requests a lease by name. Using certificates alone requires no token registration. Named and typed `HttpClient` registrations can also use API keys or HTTP Basic authentication directly without enabling AccessTokens.

Follow the shared [authentication defaults](spec-common-utilities-access-tokens.md#authentication-defaults) for local and hosted development. Configure transport and authentication separately on each consumer. Selecting mutual TLS always requires TLS and a usable client certificate. Apply the [HTTP client destination checks](spec-common-utilities-access-tokens.md#http-client-authentication) before presenting a certificate. Keep the token endpoint's credentials separate from the API's credentials.

Certificate lifecycle reporting excludes `INotifier`. Do not register a notifier, publish lifecycle messages, or introduce a dependency from `Common.Utilities` to an application notification service. The SMTP integration remains in scope as a certificate consumer. File and configuration change signals remain local reload triggers.

## Named registrations

As a module author, I want to declare a certificate by purpose so that deployments can choose a source without changing my code.

- Combine repeated `AddCertificates` calls into one host registry. Support fluent registration, configuration, and a combination of the two.
- Compare logical names with `StringComparer.OrdinalIgnoreCase` across modules, configuration, and lookups. Each name has one cache entry, one status record, and one dashboard row.
- Merge compatible requirements from all modules. Explicit fluent settings take precedence over configuration. When code selects a source, load only that source. When code only declares requirements, configuration can supply the source. Preserve all requirements imposed by the consuming integrations.
- Detect conflicting source declarations at the same precedence before loading either source. Log an error with the logical name and safe reason, mark the registration as failed, and apply its [failure policy](#failure-policies). Never let registration order select a source.
- Keep the registration visible even when the source has never yielded a certificate. An unknown name cannot create a registration or trigger an ad hoc load.
- Apply the same validation, status reporting, and expiration monitoring to every source.

Verify both module registration orders. If one module requires a private key for `partner-api` and another requires client authentication for `Partner-API`, the configured source must satisfy both requirements. If the two modules specify different files for that name, verify that the default policy lets the host start, neither file is read, and only dependent operations fail.

### Certificate sources

| Source | Proposed builder method | Input |
| --- | --- | --- |
| File | `FromFile` | PFX, P12, CER, CRT, or DER file |
| PEM | `FromPemFile` | PEM certificate and an optional separate private key file |
| Operating system store | `FromStore` | Store name, location, and a thumbprint or subject |
| Configuration | `FromConfiguration` | A setting containing Base64 certificate data or PEM text |
| In memory | `FromCertificate` | An existing `X509Certificate2` |
| Factory | `FromFactory` | An asynchronous loader with access to dependency injection |
| [Secrets](#certificates-from-secrets) | `FromSecret` | A secret name for PFX, P12, DER, or PEM content in the selected provider |
| Azure Key Vault | `FromAzureKeyVault` | Vault, certificate name, and optional version |
| Custom provider | `FromProvider<TProvider>` | An application-defined source implementation |

Keep configuration of the registration separate from configuration as a data source. For example, code can require a client certificate named `partner-api` while the host's `Certificates` section supplies its file path and a password reference. A configuration-only registration can also point to a setting that holds the certificate itself.

### Configuration changes at runtime

Resolve each registration at startup. Adding, renaming, or removing a registration requires a restart. The same applies to changes to source type, paths, selectors, configuration key names, requirements, policies, monitoring thresholds, and reload intervals. Manual and automatic reloads both use the registration resolved at startup.

With automatic reload enabled, pick up changed certificate or key file contents, new certificate data or password values at existing configuration keys, matching store renewals, and new versions of an unpinned Key Vault certificate. Apply the usual [rotation rules](#rotation) to each replacement.

Test a configuration update that changes both the file path and the value behind the existing password reference. Verify that the running host reads the original path with the new password and only uses the new path after restart.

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
- Support [managed identity, federated workload identity, and an injected Azure credential](spec-common-utilities-access-tokens.md#azure-credentials) for Key Vault without requiring AccessTokens. Allow a certificate name and an optional version. A public certificate alone cannot satisfy a private key requirement.
- Exclude secrets, private keys, raw certificate data, and unsanitized provider errors from diagnostic results, exceptions, logs, health reports, and dashboard responses. Test this with recognizable synthetic values in a failing source.

### Named password references

Allow a registration to reference a named [secret](spec-common-utilities-secrets.md#consumers) for its password. Resolve it on each load and reload. Keep passwordless imports and direct password sources independent of Secrets. Ordinary reads follow the [host's secret cache policy](spec-common-utilities-secrets.md#refresh-and-availability). Cache expiration alone does not replace a loaded certificate. Follow the [rotation rules](#rotation) for changes to either input.

### Certificates from Secrets

Use the proposed `FromSecret` source on a named registration. The certificate name identifies the purpose. The secret name identifies the stored value. Storing a certificate in Secrets alone never registers it for use.

```csharp
services.AddCertificates(certificates => certificates
    .Add("shipping-client", certificate => certificate
        .FromSecret("shipping-pfx")
        .WithPasswordFromSecret("shipping-password")));
```

- On each load or reload, read the current [certificate content](spec-common-utilities-secrets.md#binary-secrets) through `ISecretProvider`. Import PFX, P12, or DER bytes or PEM text in memory. Resolve an optional password independently. Use the existing validation, lease, rotation, and failure policies. A failed replacement leaves any previously valid lease intact.
- Keep `FromAzureKeyVault` available for direct vault certificate access without enabling Secrets. When using a [Key Vault certificate's backing secret](https://learn.microsoft.com/en-us/azure/key-vault/certificates/about-certificates#exportable-or-non-exportable-key), enforce the private key requirement on the material actually returned. A non-exportable private key remains unavailable through Secrets.
- Keep raw material and passwords out of certificate diagnostics regardless of the secret's display setting. A certificate required before host startup needs a source independent of [deferred EF Core database readiness](spec-common-utilities-secrets.md#ef-core-database-readiness), even if the key already exists.

Replace a PFX while a lease is outstanding. After reload, check that a new lease uses the new thumbprint and the original lease remains usable. Repeat with missing content, a wrong password, malformed bytes, and a public certificate where a private key is required.

## Initial loading

As a host developer, I want to control when each registration first contacts its source so that a rarely used integration can defer its work.

| Mode | First load and validation |
| --- | --- |
| `OnStartup` (default) | Await the first check or its timeout, then apply the [failure policy](#failure-policies). Continue startup without waiting for retries. |
| `InBackground` | Begin after the host starts. |
| `OnDemand` | Begin on the first consumer request or an authorized dashboard **Load** action. |

- Run `OnStartup` checks before accepting requests. Always check mandatory Kestrel HTTPS certificates before binding, even when a later mode was requested. The [StartupTasks service](../../src/Application.Utilities/StartupTasks/StartupTasksService.cs) waits for `ApplicationStarted`, so these checks need an earlier hosting lifecycle hook.
- If certificate material or its password returns [`SecretsNotReady`](spec-common-utilities-secrets.md#ef-core-database-readiness), defer the load and let startup continue. Report the dependency in Diagnostics. Automatically resume the pending load once Secrets is available. Preserve unused `OnDemand` registrations and the [mandatory Kestrel binding rule](#failure-policies).
- Share a single load per name across concurrent requests and a background load. Cache the validated certificate. Verify that concurrent callers invoke the source once and receive independent leases.
- Apply the [load timeout](#operational-defaults) to each attempt. A timeout ends the attempt with a structured failure. A late result cannot replace a newer certificate.
- Report **Not loaded**, **Loading**, **Loaded**, or **Failed** for the initial attempt. Apply the [readiness rules](#readiness-during-initial-loading) until the check finishes. Reading the dashboard or health check must leave an unused `OnDemand` source untouched.

### Cancellation of shared loads

Cancel a caller's wait immediately with `OperationCanceledException` and issue no lease to that caller. A request cancelled before it starts cannot initiate a load. Once a load or reload starts, only the configured timeout or host shutdown can cancel the shared work. Even if every caller cancels, finish the attempt and cache a successful result. Caller cancellation alone never marks a load as failed, changes health, or schedules a retry.

Test two concurrent callers waiting on a blocked source. Cancel one and verify that the other receives a lease from the same attempt. Repeat with both callers cancelling. Complete the source successfully and verify that the next acquisition uses the cache. Record two cancelled acquisitions, one successful load, and no outstanding leases before that next acquisition.

## Acquisition and replacement

As a caller, I want to keep using a certificate for one operation even if the host replaces it concurrently.

- All new public service and provider operations follow [DevKit Results](../features-results.md), including custom sources, factories, validation, reloads, and status queries. Return `Result<T>` for a value and `Result` for an operation with no payload. Represent expected failures with typed, sanitized errors. Preserve [caller cancellation](#cancellation-of-shared-loads) and existing framework signatures.
- `ICertificateProvider.GetAsync(name, cancellationToken)` returns a `Result<CertificateLease>`. A failed result must never carry a lease. Keep `GetRequiredAsync` as an opt-in extension outside the provider interface that unwraps `GetAsync` using `ThrowIfFailed()`.
- A successful lease exposes `Name`, `Certificate` as an `X509Certificate2`, `Thumbprint`, `ExpiresAt`, `HasPrivateKey`, and `Source`. Consumers dispose the lease and use its certificate only while the lease is active. They never dispose the underlying certificate through the lease.
- The provider owns its cache. After replacement, new acquisitions see the replacement. Existing leases continue to refer to the prior certificate.

### Certificate ownership

| Source | Default ownership | Who disposes the certificate |
| --- | --- | --- |
| File, PEM, operating system store, configuration, Secrets, Azure Key Vault | `Owned` | DevKit |
| `FromCertificate` | `Borrowed` | The caller supplying the instance |
| `FromFactory`, `FromProvider<TProvider>` | `Owned` | DevKit |

For externally supplied instances, factories, and custom providers, allow an explicit override through `WithOwnership(CertificateOwnership.Borrowed)` or `WithOwnership(CertificateOwnership.Owned)`. A factory returning a shared instance must declare it borrowed. The external owner keeps borrowed certificates usable through the last lease. DevKit never disposes them.

On replacement or shutdown, retire the active certificate. Dispose an owned certificate exactly once after its last lease ends. Immediately dispose rejected, superseded, or late owned candidates when no active cache entry or lease uses them.

Verify that disposing one of two concurrent leases leaves the other usable through rotation. Test both ownership modes on rejection, timeout followed by late completion, replacement, and shutdown. Confirm that the external owner can still use a borrowed certificate after the last lease ends.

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

## Partner trust

As a developer, I want one HTTP client to trust a partner's private certificate authority without changing trust for the host or other clients.

Use the operating system trust store by default. Configure server trust independently of the certificate the client presents for mutual TLS. The proposed registration trusts either of two named roots during a partner's CA rotation.

```csharp
services.AddHttpClient("shipping")
    .Configure(c => c
        .WithClientCertificate("shipping-client")
        .WithTrustedCertificateAuthority("shipping-ca")
        .WithTrustedCertificateAuthority("shipping-next-ca"));
```

- Resolve each authority through the named Certificates registry. Only the public CA certificate is needed. Apply [.NET custom root trust](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.x509certificates.x509chaintrustmode?view=net-10.0) to this client's [TLS chain policy](https://learn.microsoft.com/en-us/dotnet/api/system.net.security.sslclientauthenticationoptions.certificatechainpolicy?view=net-10.0). With named roots configured, accept only chains anchored at one of those roots. Never fall back to system trust when no configured root is usable.
- Validate the server hostname, certificate dates, chain, and intended usage. Report sanitized validation failures in Diagnostics. Keep destination approval and client authentication independent of server trust.
- When a named CA rotates, apply the new set to fresh connections using the [HTTP client rotation rules](#rotation-by-integration). Existing requests can finish. A partner's trust policy never changes a sibling client, token endpoint, or process-wide setting.

### Development server validation bypass

Keep server validation enabled by default under the [authentication defaults](spec-common-utilities-access-tokens.md#authentication-defaults). Allow an individual HTTP client to opt out explicitly for local or hosted development. Follow the [existing DevKit option name](../../src/Infrastructure.Azure.Cosmos/CosmosClientOptionsBuilder.cs).

```csharp
services.AddHttpClient("shipping")
    .Configure(c => c.IgnoreServerCertificateValidation());
```

- Support `IgnoreServerCertificateValidation(false)` to restore validation with the configured roots or the system defaults. When the client uses `RequireHttps()`, [log a configuration error](spec-common-utilities-access-tokens.md#startup-validation) for an enabled bypass and block the affected client. Keep the host running. A validation failure never enables the bypass automatically.
- The [bypass accepts any server certificate](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclienthandler.dangerousacceptanyservercertificatevalidator?view=net-10.0), including a hostname mismatch, expired certificate, or untrusted issuer. TLS still encrypts the connection, but the client cannot verify the server's identity. Use disposable test credentials. Preserve origin restrictions, redirect handling, and all requirements for the client's own certificate.
- Log a warning once at startup for each affected client and display **Server certificate validation disabled** on the HTTP Clients tab. Apply the same trust setting to the client's external API checks.

Test two clients against the same private server. Only the client with the correct named root should succeed by default. Test wrong hostnames, expiration, two overlapping roots, and rotation through an existing client. Enable the bypass for just one client and verify its warning and isolation. Disable it and confirm invalid servers fail again. Repeat with `RequireHttps()` and verify rejection before any request.

Signing through a remote key service is reserved for the [remote cryptographic operations proposal](spec-common-utilities-remote-cryptography.md).

## Validation

As a developer, I want to know whether a certificate can serve the intended operation before I use it.

- Check validity at acquisition, including cache hits. Reject expired and future-dated certificates for ordinary use. An approaching expiration produces a warning.
- Enforce applicable key usage and extended key usage restrictions and any required private key. Preserve the framework's own validation.
- Support optional checks for chain trust, revocation, subject, issuer, thumbprint, and customer rules. Report each failed check separately on the dashboard.
- Allow explicitly designated historical certificates to decrypt existing Data Protection keys. Keep them out of general lookup for new operations. Test that historical decryption cannot enable new signing or encryption.

### Expiration monitoring

As an operator, I need advance notice of each renewal deadline, including certificates that see no traffic.

- Use the host's `TimeProvider` and UTC timestamps. Evaluate on load, on every acquisition, and at the [expiration check interval](#operational-defaults) for known certificates, even with automatic reloading disabled. Do not fetch a source solely to calculate remaining time.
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

As an operator, I want certificate failures to affect readiness according to their importance while unrelated operations stay available.

Both policies let the host start. When no usable certificate is available, log a structured error with the registration name and safe reason, reject dependent operations, and keep the failure visible in Diagnostics. The policy determines the registration's contribution to readiness.

| Policy | Readiness when no usable certificate is available |
| --- | --- |
| `Required` (default) | `Unhealthy` |
| `Optional` | `Degraded` |

When an [unavailable secret](spec-common-utilities-secrets.md#unavailable-secrets) blocks a load or reload, record a diagnostic and apply the existing rules for startup, retries, and lease eligibility. Exclude the lookup failure itself from certificate health, including the reload failure contribution. Continue to assess independent certificate conditions such as expiration or invalid certificate data.

The only startup exception is a mandatory Kestrel HTTPS binding without a usable server certificate. Log the binding failure and stop startup under either policy. Never substitute another certificate or fall back to HTTP.

- Apply the [retry and recovery rules](#failed-reloads-and-recovery) to both policies from the first failed load. When automatic reload is enabled, retry in the background. A validated replacement restores dependent operations without restarting the host.
- Exercise both policies with a missing file, an unreadable certificate, a timeout, and a validation failure. Verify that the host starts, logs the error, serves unrelated requests, and reports the expected readiness. Verify that omitting the policy has the same effect as `Required()`.
- Restore a missing file after startup and verify automatic recovery. Repeat after a failed reload lets the last usable certificate expire. Check the readiness transition for each policy and verify that the next acquisition succeeds after replacement.
- Return a structured error for a failed acquisition. Distinguish an unknown name, missing certificate, load failure, and failed validation. Show the registration and safe reason on the dashboard while the host runs.
- Never skip authentication, select an unrelated certificate, or downgrade the transport. Verify that an unavailable optional client certificate prevents the request from being sent.
- Configure a mandatory Kestrel HTTPS binding with an unavailable server certificate and `OnDemand`. Verify that startup checks the certificate immediately and fails securely under both policies.

## Rotation

As an operator, I want to replace a certificate at its registered source while the host continues serving other requests.

- Enable automatic reload by default for sources that support it. Watch certificate and key files with a periodic fallback. Poll the operating system store and unpinned Key Vault registrations. Subscribe to configuration change notifications when available and reload only registrations whose referenced certificate data or password value changed. Allow polling or notifications for factories and custom providers. An existing in-memory instance has no replacement source.
- With automatic reload enabled, schedule a check immediately after a committed local change to a referenced certificate secret or password. Invalidate the affected secret cache entry first. Use the existing reload worker to check for external changes at the [configured interval](#operational-defaults), independently of EF configuration polling. Include password references on file registrations. Coalesce overlapping checks for the same certificate.
- A manual certificate reload bypasses the Secrets cache for both material and password. If the two values change separately, keep the [failed reload policy](#failed-reloads-and-recovery) in force until the pair validates. Test both update orders, a remote change with a warm cache, and recovery after [database readiness](spec-common-utilities-secrets.md#ef-core-database-readiness).
- Respect explicit thumbprints and vault versions on every lookup. Keep automatic checks from triggering an unused `OnDemand` registration. Disabling automatic reload leaves expiration monitoring active.
- Support `ReloadOnChange()`, `ReloadEvery(interval)`, and `DisableAutoReload()` per registration. Expose `ReloadAsync(name, cancellationToken)` and `ReloadAllAsync(cancellationToken)` for explicit requests. Wrap the single outcome or batch report in `Result<T>`. Preserve each name's outcome in the batch report, including failures and skipped fixed instances or unused on-demand registrations.
- Combine overlapping work per name and debounce bursts of file events. Reuse the [background worker](../../src/Common.Utilities/Hosting/BackgroundWorkerService.cs) and [debouncer](../../src/Common.Utilities/Resiliancy/Debouncer.cs) where applicable.
- Resolve credentials again, load the candidate, and validate it before an atomic swap. New leases use the replacement. Do not interrupt existing leases or connections.
- Track the last attempt, its outcome, the last actual replacement, and the most recent failure separately. Test that unchanged polls, failed checks, and repeated notifications for one replacement cannot inflate the rotation count.

### Operational defaults

Configure these limits at startup. They apply independently to each registered name.

| Setting | Default |
| --- | --- |
| Timeout per load or reload, including validation | 30 seconds |
| Initial retry delay | 5 seconds |
| Retry strategy | Exponential backoff with jitter |
| Maximum retry delay, including jitter | 5 minutes |
| File change debounce | 1 second after the last event |
| File fallback check | Every 15 minutes |
| Store and unpinned Key Vault polling | Every 15 minutes |
| Certificate material or password referenced through Secrets | Every 15 minutes |
| Expiration check | Hourly |
| Reload history | Last 64 completed reload attempts per name, in memory |

Manual retries bypass the delay and join any active attempt. A successful load or reload resets the delay for that name. Keep only sanitized attempt details in history. Evict the oldest entry when the limit is reached.

Use a controlled clock to verify the timeout, retry cap, reset after success, and manual retry during backoff. Confirm that a burst of file events triggers one check and that the fallback detects a missed change. After 65 reloads of one name, verify that its history contains attempts 2 through 65 and that another name's history is unchanged.

### Rotation by integration

Each adapter adopts a validated replacement without a host restart. Let existing work finish and release each lease when the last operation or connection that depends on it finishes. Apply the [ownership rules](#certificate-ownership) to retired certificates.

| Integration | First use of the replacement |
| --- | --- |
| `HttpClient` mTLS | Route the next request through a fresh connection pool, even for an existing client. Stop sending new requests through the old pool and drain its in-flight requests. |
| `HttpClient` trusted authorities | Use the updated roots for new requests through a fresh connection pool. Drain requests using the previous policy. |
| [OAuth trusted authorities](spec-common-utilities-access-tokens.md#oauth-server-trust) | Use the updated roots for new discovery and token requests through fresh connections. Allow existing requests to finish. |
| OAuth client authentication | Use the replacement on the next token request that signs a client assertion or uses mutual TLS. |
| Certificate-bound access tokens | On rotation, obtain a new token with the replacement certificate before sending a new API request. Present that same certificate to the API. |
| Kestrel HTTPS | Select the replacement at the next TLS handshake that requires a server certificate. Established connections continue. |
| JWT signing | Sign the next token with the replacement's private key. |
| JWT validation | Use the updated verification keys for the next token validation. |
| [EF Core Secrets](spec-common-utilities-secrets.md#certificate-protection) and [in-memory Secrets](spec-common-utilities-secrets.md#in-memory-provider-for-tests) | Require an independent RSA certificate, a private key of at least 2,048 bits and Key Encipherment when constrained. Permit expired keys only through an explicit historical name. Reject store dependencies and the built-in Azure Key Vault source. Same-key renewal preserves access. A different key requires an explicit wrapper update. The in-memory wrapper lasts for one host. |
| Data Protection | Protect the next newly created key with the replacement. Keep explicitly registered historical certificates available to decrypt existing keys. |
| SMTP | Present the replacement on the next connection. Allow an active send to finish. |

Test each boundary with a real adapter operation before and after the swap. For `HttpClient`, keep a request open across rotation, issue another through the same client, and verify that the server sees the replacement on the second request while the first completes successfully.

Configure authentication at the token endpoint and at the external API independently. Using a certificate to obtain a token does not automatically present that certificate to the API. Opt into [certificate-bound access tokens](https://www.rfc-editor.org/rfc/rfc8705.html#section-3) explicitly. Test rotation between token acquisition and dispatch. A matching registration name alone is insufficient after rotation. Never send a token bound to the previous certificate over a connection using its replacement.

### JWT verification after rotation

By default, verify tokens with the active key only. Applications can opt into a single overlap window with `WithPreviousSigningKeys(duration)`. Choose a duration that covers the longest accepted token lifetime plus clock skew. During the window, retain only the previous public keys in memory for verification. Match the token's `kid` against the permitted keys for that issuer. Only the active key can sign new tokens.

Stop accepting each previous key when its window ends, its certificate expires, or revocation becomes known, whichever comes first. For overlap across restarts, explicitly register the previous public certificate by name with the original UTC cutoff. DevKit does not persist key history. Verify that restarting cannot extend the cutoff and that an unknown `kid` fails validation.

### Failed reloads and recovery

As an operator, I need to see a failed replacement even when the previous certificate still serves requests.

- If the source is unavailable or the replacement fails to load or validate, report the failed attempt. By default, continue issuing leases for the previous certificate only while it satisfies the current requirements. Report `Degraded` while serving it. Show the active certificate and the failed attempt separately on the dashboard.
- With `FailOnReloadError()`, reject new acquisitions after a failed reload until a subsequent check succeeds. Keep outstanding leases valid for their existing operations.
- Reject new ordinary acquisitions immediately if the current certificate expires or its revocation becomes known, even between retries. When no usable certificate remains, apply the [failure policy](#failure-policies). A historical decryption policy does not restore ordinary access.
- Retry automatic reloads with configurable exponential backoff except for [circular dependencies](spec-common-utilities-access-tokens.md#circular-dependencies). A successful validated check resets the backoff and clears the reload failure. Recompute health from the remaining conditions. Preserve the prior failure for diagnostics.
- Test two failed reloads followed by a successful check of the original certificate. Expect two failure outcomes, one recovery, and zero rotations. Repeat with a valid replacement and expect one rotation. Verify both policies with a controlled clock that crosses expiration before the next retry.

## Monitoring without a dashboard

As a worker service owner, I want to inspect certificate availability and monitor renewal deadlines without adding a web host.

| Contract | Behavior |
| --- | --- |
| `ILogger<T>` | Write structured entries on first load, failure transitions, replacement, recovery, and changes in date status. Include the logical name, source kind, operation, outcome, and a safe reason code where applicable. Log normal operations at Information, recoverable issues at Warning, and failures at Error. Use the [expiration levels](#expiration-monitoring) for date changes. |
| `IMetricsService` | `WithMetrics()` enables the [certificate instruments](#metrics) when the host supplies DevKit Metrics. |
| `IHealthCheck` | `WithHealthChecks()` contributes one aggregate check named `Certificates` tagged `ready` and `certificates`. Follow the [worker health registration](../../src/Common.Utilities/Hosting/BackgroundWorkerServiceCollectionExtensions.cs) for idempotent composition. |
| `ICertificateStatusProvider` | Register with `AddCertificates`. Return `Result<IReadOnlyList<CertificateStatus>>` from `GetAll()` and `Result<CertificateStatus>` from `GetStatus(name)`. An unknown name returns a lookup error. A registered missing certificate returns its status successfully. |

Keep the following behavior consistent across the provider, logs, health checks, and dashboard.

- Use the same immutable status data for the dashboard, health aggregation, and programmatic inspection. Separate load state, date validity, current availability, and last reload outcome. Record times as UTC `DateTimeOffset` values. Leave unobserved values absent. Never include a lease, live certificate, secret resolver, or source settings in a snapshot.
- Reading status cannot start a load, increment acquisition metrics, or reset a retry delay. Verify that multiple registrations and repeated health checks leave an unused on-demand source untouched.
- Combine the failure policy, date status, and reload outcome. Return the worst applicable health in the order `Unhealthy`, `Degraded`, `Healthy`. Include aggregate counts and keep individual identities and error details out of probe responses.
- Test a generic host with the dashboard, notifier, and metrics service absent. Add the health and metrics integrations independently. Verify that lifecycle logs and snapshots remain available and an instrumentation failure never changes the result of a certificate operation.

### Readiness during initial loading

| State | Contribution to readiness |
| --- | --- |
| Unused `OnDemand` registration | Neutral. Exclude it from severity aggregation until the first load starts. |
| Initial load deferred by `SecretsNotReady` | Neutral. The global Secrets check reports provider unavailability. |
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

## Certificates tab

As an operator, I need to distinguish unavailable certificates from failed replacement attempts so that I can tell which integrations still work.

Use the **Certificates** tab on the shared [Integrations dashboard](spec-common-utilities-access-tokens.md#integrations-dashboard). Certificates must remain fully usable on their own. Follow the [Services catalog and detail dialog](../../src/Presentation.Web/Services/Dashboard/Pages/Content.cshtml) and the [Health availability states](../../src/Presentation.Web/Health/Dashboard/Pages/Content.cshtml).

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
| Usage | Active leases, acquisition count, configured consumers, and [links to dependent tokens and clients](spec-common-utilities-access-tokens.md#dependency-links). For material or passwords sourced from Secrets, link authorized readers to the key on the [Secrets page](spec-common-utilities-secrets.md#secrets-dashboard). |
| Diagnostics | Sanitized errors and recovery details |

### Operational actions

As an authorized operator, I want to retry a corrected deployment without restarting the host.

- Keep the dashboard read-only by default. Readers can refresh the snapshot and copy public identifiers. Put `WithDashboard` in `Presentation.Web`. Require both `AllowOperations()` and a configured authorization policy for operational access.
- Enforce authentication, the configured policy, and antiforgery validation on the server for every operational POST. Follow the [Caching dashboard filter](../../src/Presentation.Web.Caching/Dashboard/CacheDashboardAuthorizationFilter.cs). A direct request without permission or a valid token must not invoke the provider, even if the dashboard allows anonymous reads.
- Route **Validate**, **Load**, **Reload**, **Reload all**, and **Retry** through the provider. Enforce action eligibility on the server. Accept registered names only. Validation checks the loaded certificate without fetching a replacement. Load starts the first check of an unused on-demand registration. Reload reads the registered source again. Retry bypasses the pending delay after a failure and shares an in-progress attempt.
- Confirm **Reload all** before execution. Show eligible names and report individual outcomes, including skipped and failed registrations. The action applies to the host receiving the request. Preserve the active filters when refreshing the results.
- Audit operational requests with a structured action, actor reference, target, time, outcome, and correlation ID. Exclude credentials, submitted tokens, and sensitive source settings. Test denied and successful operations, failed retries, and mixed batch outcomes. Do not expose certificate upload, deletion, export, or editing of registrations or credentials.

## Acceptance criteria for implementation

Use generated test certificates and a controlled clock. Exercise every source with valid, missing, and invalid inputs where applicable. Cover encrypted PEM and PFX imports, a separate mismatched key, ambiguous store selection, pinned vault versions, and non-exportable keys. Use isolated store fixtures and a test double for the vault client.

Test host startup, actual adapter behavior, status reporting, and authorized dashboard operations separately from provider unit tests. Verify rotation with outstanding leases and with a failed reload followed by recovery. Check all diagnostic channels for secret leakage.

During implementation, cover the agreed behavior in the customer feature documentation, including the registration API, sources, integrations, failure policies, rotation, monitoring, dashboard, and troubleshooting. Verify examples, defaults, and instrument names against the shipping APIs.
