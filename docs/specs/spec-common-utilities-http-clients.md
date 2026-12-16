---
created: 2026-12-13
status: implemented
---

# HTTP Clients in Common.Utilities

See the [HTTP Clients guide](../common-utilities-http-clients.md) for configuration, authentication, diagnostics, and failure simulation examples.

Applications can configure named and typed HTTP clients for external APIs. Operators can test a configured health endpoint and inspect the outcome from the [Integrations dashboard](spec-common-utilities-access-tokens.md#integrations-dashboard).

## Client configuration

As a developer, I want to configure a partner API once so that application calls and diagnostics identify the same dependency.

- Compose the existing `IHttpClientFactory` registrations in `Common.Utilities`. Follow the [correlation ID extensions](../../src/Common.Utilities/Http/CorrelationIdPropagationServiceCollectionExtensions.cs) for named and typed clients. Keep the dashboard optional.
- Configure the base address, headers, timeout, and optional authentication per client. Leave unrelated clients unchanged.
- Follow the [authentication defaults](spec-common-utilities-access-tokens.md#authentication-defaults) and [destination checks](spec-common-utilities-access-tokens.md#http-client-authentication). Support direct credentials, [Secrets](spec-common-utilities-secrets.md), [Certificates](spec-common-utilities-certificates.md), and named [AccessTokens](spec-common-utilities-access-tokens.md) independently.
- Resolve API keys and Basic passwords from `Common.Secrets` once per outgoing operation when the client references a secret by name. Follow the [Secrets cache policy](spec-common-utilities-secrets.md#refresh-and-availability). Do not capture the resolved credential in client defaults or retain it on a pooled handler between requests.
- Keep the standard `HttpClient` contract. Use DevKit `Result<T>` for new public service and provider operations that return a value.

### Registration by convention

Extend the `IHttpClientBuilder` returned by `AddHttpClient`. All three `Configure` overloads work with named and typed clients and return the same builder so callers can chain standard .NET extensions and keep their existing handlers. Use [`IHttpClientBuilder.Name`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.dependencyinjection.ihttpclientbuilder.name?view=net-10.0) as the client name for configuration, diagnostics, and dashboard registration.

```csharp
services.AddHttpClient("shipping")
    .Configure(configuration);
```

Given the application configuration root, `Configure(configuration)` reads `HttpClients:{builder.Name}`. The example binds only `HttpClients:shipping`. The client name appears once in the registration.

```json
{
  "HttpClients": {
    "shipping": {
      "BaseAddress": "https://shipping.example.com/",
      "HealthCheck": {
        "Endpoint": "/health"
      }
    }
  }
}
```

For hybrid setup, pass the configuration root and callback in one call. Bind the client's section first. Explicit fluent settings always override the corresponding configuration, including an explicit `false`. Keep settings that code leaves untouched. In this example, the client retains the configured base address and health endpoint and adds resilience.

```csharp
services.AddHttpClient("shipping")
    .Configure(configuration, c => c.WithResilience());
```

For code-only setup, pass just the callback. This overload does not bind a configuration section.

```csharp
services.AddHttpClient("shipping")
    .Configure(c => c
        .WithAccessToken("shipping-token")
        .WithMetrics()
        .WithResilience());
```

Enforce host authentication requirements in all three forms. Include each participating client once on the HTTP Clients tab when the dashboard is enabled. Keep individual authentication extensions usable independently. Verify that two registered names bind different sections, that a typed client uses its builder's name, and that hybrid configuration preserves existing handlers without duplicating metrics, checks, or dashboard entries.

Use the asynchronous pipeline for every participating client. Reject synchronous `Send` with `NotSupportedException` before dispatch. Preserve synchronous behavior for clients without DevKit registration.

Capture the native base address and timeout per client after all factory callbacks finish. Verify both callback orders with two clients that share a pooled handler and use different origins. Neither client may send credentials to the other's origin unless explicitly trusted. Keep any explicit DevKit base origin and timeout policy in force.

### Authentication precedence

Resolve each authentication choice before validating the client or looking up credentials. Basic and bearer both set `Authorization`, so a fluent choice of either replaces the configured choice automatically. An API key in its own header or query parameter and a client certificate can accompany either scheme.

```csharp
services.AddHttpClient("shipping")
    .Configure(configuration, c => c.WithAccessToken("shipping-token"));
```

| Configured authentication | Fluent choice | Effective authentication |
| --- | --- | --- |
| Basic | Bearer | Bearer |
| Bearer | Basic | Basic |
| Bearer A | Bearer B | Bearer B |
| API key A | API key B | API key B |
| API key and mutual TLS | Bearer | API key, mutual TLS and bearer |
| Basic, API key and mutual TLS | Bearer | Bearer, API key and mutual TLS |

Test the example with a configured Basic password from Secrets and an independent API key. Verify that only the API key and bearer token reach the partner and the client never requests the Basic password. Make the selected token unavailable and verify that the client never falls back to Basic. Repeat with Basic and bearer both specified in the same fluent callback and verify a configuration error.

### API key placement

Support `ApiKeyLocation.Header` and `ApiKeyLocation.Query` for literal, configuration and Secrets sources. Default to the `X-Api-Key` header. In query mode default to `apikey`. Accept a custom name in code or through `ApiKey:HeaderName` or `ApiKey:QueryParameterName`. Infer the location from the name setting when `ApiKey:Location` is absent. Reject incompatible settings. A fluent API key replaces the entire configured API key, including its location and name.

Reject an existing parameter with the same decoded name, ignoring case, before resolving a key. On each authenticated attempt append the escaped key value once, preserving existing parameters and the fragment. Restore the original URI on completion, failure and cancellation. Keep query credentials out of DevKit logs and diagnostics. Verify that retries share a single lookup, rotation affects the next operation, and anonymous probes omit the key.

### Authentication at startup

Follow the [nonfatal startup validation rules](spec-common-utilities-access-tokens.md#startup-validation). Log the affected client and safe reason, show **Configuration error**, and block requests that require the invalid setup before any network call. Keep the host and other clients running. A local configuration error or [circular dependency](spec-common-utilities-access-tokens.md#circular-dependencies) cannot trigger a transient retry or a simulated success.

Apply the [authentication composition rules](spec-common-utilities-access-tokens.md#http-client-authentication) to the merged settings. With `WithAccessToken("shipping-token")`, a client skips bearer authentication only when the [named registration is explicitly disabled](spec-common-utilities-access-tokens.md#disabled-tokens-on-http-clients). Keep the configured API key and client certificate in force. If the client specifies `RequireAuthentication()`, a disabled token blocks the request. An unknown token name, invalid registration, or failed acquisition without a usable cached token always blocks the request.

When a required credential is blocked by [`SecretsNotReady`](spec-common-utilities-secrets.md#ef-core-database-readiness) and no usable credential remains, stop before dispatch. Record zero API attempts. Never queue the request for later, retry anonymously or simulate success. Verify that a new request succeeds after initialization through the same client.

### Server certificate validation

Apply the [partner trust policy](spec-common-utilities-certificates.md#partner-trust) per named or typed client. Default to system trust. Configure named private roots with `WithTrustedCertificateAuthority(name)` or the `HttpClients:shipping:TrustedCertificateAuthorities` array. Use the same policy for ordinary requests and external API checks, including anonymous checks.

A client can explicitly [bypass server validation](spec-common-utilities-certificates.md#development-server-validation-bypass). Set `HttpClients:shipping:IgnoreServerCertificateValidation` to `true` or call `IgnoreServerCertificateValidation()`. The default is `false`. Apply fluent overrides after configuration. With `RequireHttps()`, reject a bypass or an HTTP endpoint on the client or its OAuth issuer. Log an error before any call.

## External API health checks

As an operator, I want to test the health endpoint of a registered API from the application host so that I can diagnose a failing integration.

For example, the `shipping` client calls an external carrier. The host can configure a health endpoint such as `/health` for that client. A test reports the outcome for that endpoint. A successful check alone cannot establish that every shipping operation works.

- Require an explicitly configured endpoint to run a check. Never infer a path from the base address or assume `/health`. Disabling the check leaves ordinary client requests unchanged.
- Select the registered client by name. Resolve the target from its configuration on the server. An operator cannot supply a different destination, credentials, or request body.
- Report the client name, UTC check time, duration, outcome, and HTTP status when available. Distinguish an HTTP error response from a timeout, connection failure, or credential failure. Exclude response bodies, raw headers, secrets, and sensitive URL components.
- Keep diagnostic calls distinguishable from ordinary API requests. Verify with two test APIs that a check for one client contacts only its configured target. Verify that a missing endpoint causes no request.

### Enabling and running checks

| Per-client configuration | Dashboard state | Behavior |
| --- | --- | --- |
| Endpoint omitted or blank, even with `Enabled(true)` | Not configured | Skip all checks. |
| Endpoint configured with `Enabled(false)` | Disabled | Retain the endpoint and skip all checks. |
| Endpoint configured and enabled (default when supplied) | Not tested until the first result | Allow manual tests and any explicitly scheduled checks. |

- Offer **Test connection** when the check is enabled and the operator has permission. Apply the [dashboard operation safeguards](spec-common-utilities-certificates.md#operational-actions). Enforce eligibility on the server for every request.
- Keep scheduled checks off by default. Allow the host to configure a background interval per client independently of dashboard access.
- Only an explicit test or a scheduled check can contact the external API. Optional reporting through `HealthCheckService` reads the last recorded result. The [Health page](../../src/Presentation.Web/Health/Dashboard/Pages/Content.cshtml), [overview card](../../src/Presentation.Web/Health/Dashboard/DashboardPageProvider.cs), [console](../../src/Presentation.Web/ConsoleCommands/Commands/HealthConsoleCommand.cs), and [MCP diagnostics](../../src/Presentation.Web/Mcp/RuntimeDiagnosticsMcpHandler.cs) can read it without generating partner traffic.

Verify that an absent endpoint or `Enabled(false)` prevents both manual and scheduled checks, including a direct dashboard request. Confirm that these cases cause no credential lookups and no external requests. Run a permitted test, then refresh all diagnostic views and verify that the recorded result remains available without another check.

### Endpoint and authentication

Apply the same rules to manual and scheduled checks.

- Resolve a relative endpoint against the client's `BaseAddress`. Allow an absolute URL only when its origin matches the base address or an additional origin explicitly trusted for that client. Check the resolved scheme, host, and effective port before acquiring credentials or connecting. Apply these checks even for anonymous requests.
- Inherit the client's [effective authentication](#authentication-at-startup) by default, including the behavior of an explicitly disabled token, API keys, Basic credentials, and client certificates. Never retry anonymously after credential acquisition or authentication fails.
- An explicit `AllowAnonymous()` applies only to the health check. Skip credential resolution and send no credentials. Leave ordinary API requests unchanged. With `RequireAuthentication()`, log an error and block a check with this override while keeping valid API operations available.

Verify that an authenticated check reaches the partner with the expected credentials. Repeat with an anonymous check and confirm that it sends neither credential headers nor a client certificate, even after an authenticated call to the same origin. Verify that an untrusted absolute URL receives no request and that a rejected credential never triggers an anonymous attempt.

### Check execution and results

Apply the same defaults to manual and scheduled checks. Configure overrides per client.

| Setting | Default | Behavior |
| --- | --- | --- |
| Method | `GET` | Send a bodyless request to the configured endpoint. |
| Expected status | Any `2xx` | Allow an explicit set of accepted status codes to replace the default. |
| Timeout | 5 seconds | Use one deadline for credential resolution, the request, any token renewal and replay, and response validation. |
| Retries | None | Skip ordinary request retries. Allow the [single authentication replay](spec-common-utilities-access-tokens.md#failures-and-retries) for an eligible request within the original deadline. |
| Follow redirects | Disabled | Evaluate the response from the configured endpoint. |
| Response validation | Disabled | After an accepted status, optionally run a custom validator that returns a DevKit `Result`. Keep response content out of diagnostics. |
| Latency warning | Disabled | When configured, compare the total elapsed time with the warning threshold. |

Report **Healthy** when the status and any configured validator pass. Report **Degraded** when a successful check exceeds the latency warning threshold. Report **Unhealthy** for a timeout, connection or authentication failure, unexpected status, or failed validation. A failure takes precedence over a latency warning. These outcomes describe the external dependency.

If an [unavailable secret](spec-common-utilities-secrets.md#unavailable-secrets) prevents dispatch, record a blocked attempt in Diagnostics. Send no request and leave the last endpoint observation and its timestamp unchanged. The blocked attempt contributes no health severity. An authentication rejection from the endpoint still counts as a failed check.

Test a `204` against the default and an explicit `200` requirement. For an accepted `200`, verify that a validator can flag an unhealthy JSON response. Check a successful response at and just above the latency threshold. Confirm that a transient failure causes no ordinary retry and that token renewal cannot restart the timeout.

### Host readiness

Choose a readiness policy per client. Only enabled checks with a configured endpoint and a schedule can contribute to readiness. Disabled, unconfigured, and manual-only checks are neutral. External dependencies never affect liveness.

| Policy | Successful check above the latency threshold | Failed check |
| --- | --- | --- |
| `DiagnosticsOnly` (default) | Neutral | Neutral |
| `Optional` | Degraded | Degraded |
| `Required` | Degraded | Unhealthy |

For participating checks, a pending first result contributes **Degraded**. A fresh, healthy result contributes **Healthy**. By default, a result becomes stale when two check intervals have elapsed since completion. Allow a per-client freshness limit. A stale result contributes **Degraded** unless the previous contribution was **Unhealthy**, which remains in effect until a fresh result replaces it.

Show the actual dependency outcome, its age, and its readiness contribution separately on the dashboard. Reading readiness never sends a request. Verify all three policies with a controlled clock, including a pending first check, a failed check, a stale result, and recovery. Confirm that a stale failure on a required client cannot improve readiness and that a failed manual-only check remains visible without affecting the host.

## Resilience

Enable resilience per client through configuration or `WithResilience()`. Use [Microsoft.Extensions.Http.Resilience](https://learn.microsoft.com/en-us/dotnet/core/resilience/http-resilience) and preserve any resilience handler already configured by the host. Enabling the feature in both configuration and code must produce a single resilience pipeline.

| Setting | Default when enabled |
| --- | --- |
| Eligible methods | `GET` and `HEAD` with replayable requests by default. Write retries require [explicit opt-in](#idempotency). |
| Transient failures | Network errors, attempt timeouts, HTTP `408`, `429`, and `5xx` |
| Retries | Up to two after the initial attempt, with exponential backoff and jitter |
| Retry delay | Respect `Retry-After` when supplied. Skip the retry if the delay would exhaust the remaining time. |
| Circuit breaker | Enabled |
| Rate limiting | Configurable per client |
| Total timeout | 30 seconds for the entire operation |
| Attempt timeout | 10 seconds, limited by the time remaining |

Use one total deadline across attempts, delays, and authentication. Never retry caller cancellation, an expired total deadline, or streaming content. Keep `401` and `403` out of transient retries. The [single authentication replay](spec-common-utilities-access-tokens.md#failures-and-retries) for an eligible `invalid_token` challenge has its own limit. Neither kind of retry resets the other's count or the deadline. [Health checks](#check-execution-and-results) retain their own timeout and skip ordinary retries.

Report retry counts, circuit breaker state, and failures through metrics and diagnostics. Verify that three consecutive `503` responses exhaust retries for a `GET`, that a `429` with a delay beyond the deadline sends no second request, and that an intervening token renewal cannot restart the retry sequence. Repeat with an existing host resilience handler and confirm that DevKit adds no second pipeline.

## Idempotency

As a developer, I want to reuse one key when retrying a shipment request so that the carrier can recognize a duplicate if the original response was lost.

```csharp
services.AddHttpClient("shipping")
    .Configure(configuration, c => c
        .WithResilience()
        .WithIdempotency());
```

- Enable idempotency explicitly. Use `Idempotency-Key` as the default header name and allow a partner-specific name. Generate one UUID per logical write when the caller provides no key.
- Preserve a caller-supplied key, including one set through `request.WithIdempotencyKey(shipmentId.ToString())`. A caller retrying the same business operation in a later invocation can supply the same key again.
- Reuse the same key for every attempt, including an eligible authentication replay. Never replay a streaming body. Enabling key propagation alone does not enable write retries.
- Require explicit opt-in to retry writes for endpoints that support deduplication. The partner API must recognize the key and prevent duplicate processing.

Test a carrier that accepts a shipment but loses the first response. For an opted-in endpoint, verify that both attempts carry the same key and payload and the carrier creates one shipment. Verify that a separate shipment receives a fresh generated key and that an endpoint without write retries receives only one attempt.

## Chaos testing

As a developer, I want to simulate failures on a selected outbound client so that I can test application recovery without changing the partner API.

Chaos is off by default. Configure it per named or typed client through the same [registration conventions](#registration-by-convention) as other settings. Support `HttpClients:shipping:Chaos:Enabled` in configuration and an explicit `Enabled(false)` in code. Disabling chaos preserves the configured simulation settings, authentication, and resilience policies.

```csharp
services.AddHttpClient("shipping")
    .Configure(configuration, c => c
        .WithChaos(chaos => chaos.Enabled(false)));
```

Verify that an unconfigured client and an explicitly disabled client send requests without injected delays or failures. Enabling chaos for one client must leave other clients unchanged.

### Supported simulations

Expose the same settings through code and configuration. Apply each simulation to the selected attempt only.

| Simulation | Observable behavior |
| --- | --- |
| HTTP error | Return a configured status such as `500`, `502`, `503`, or `504`. |
| Rate limiting | Return `429` with an optional `Retry-After` delay. |
| Network failure | Throw an `HttpRequestException` before sending. |
| Latency | Wait for a fixed duration or a random duration within a configured range. Send only if the delay completes before cancellation or timeout. |
| Timeout | Delay the attempt past its configured timeout so the client exercises its timeout handling. Respect caller cancellation. |
| Authentication failure | Return `401` or `403`. Support a configured bearer challenge for testing token renewal. |
| Custom response | Return a configured status, headers, and body. |

```csharp
services.AddHttpClient("shipping")
    .Configure(configuration, c => c
        .WithResilience()
        .WithChaos(chaos => chaos
            .Enabled(true)
            .InjectLatency(0.10, TimeSpan.FromSeconds(2))
            .InjectStatusCode(0.05, HttpStatusCode.ServiceUnavailable)
            .InjectNetworkFailure(0.02)
            .InjectTimeout(0.01)));
```

Synthetic responses and injected failures must never send the affected attempt to the partner. Identify the simulation type in logs, metrics, and diagnostics so operators can distinguish injected failures from real ones. Exclude credentials, headers, and bodies from diagnostic output.

Test each simulation against a counting transport with retries disabled. Verify that only a completed latency simulation reaches the transport, that cancellation interrupts a delay, and that a real and a simulated `503` are distinguishable in diagnostics.

### Selecting attempts

Choose one trigger per rule. Keep the probability overloads shown above. A developer can also use deterministic triggers to reproduce a failure without relying on chance.

| Trigger | Behavior |
| --- | --- |
| Probability | Use a rate from `0` to `1`. A rate of `0.05` gives the rule a 5% chance to fire on each matching attempt. |
| `First(n)` | Fire on the first `n` matching attempts only. |
| `Every(n)` | Fire on matching attempts `n`, `2n`, `3n`, and so on. |
| `Always()` | Fire on every matching attempt. |

```csharp
services.AddHttpClient("shipping")
    .Configure(c => c.WithChaos(chaos => chaos
        .Enabled(true)
        .InjectStatusCode(HttpStatusCode.ServiceUnavailable,
            trigger => trigger.First(2))
        .InjectLatency(TimeSpan.FromSeconds(3),
            trigger => trigger.Every(5))));
```

- Allow each rule to filter by HTTP method and request path. Only matching attempts advance that rule's counter. Keep counters independent per client and rule, including under concurrent use.
- Require positive counts and intervals. Reject probabilities outside the supported range. Allow an optional seed to reproduce random decisions and latency values for the same sequence of attempts.
- Apply at most one simulation per attempt. If multiple rules fire, use the first in configured order.

With the example above, verify that attempts one and two return `503`, attempts three and four pass through, and attempt five incurs the delay. Repeat with a method and path filter and interleave unmatched calls. Verify that the same matching attempts are affected. Test overlapping rules, rates of zero and one, and repeated runs with the same seed.

### Execution and exclusions

Run chaos immediately before transport on each eligible attempt, including retries and authentication replays. With [resilience](#resilience) enabled, run inside the retry, circuit breaker, and attempt timeout policies. A request rejected by an open circuit never reaches a simulation rule. Chaos also works without resilience and enables no retries of its own.

- Honor explicit enablement in any environment. Show **Chaos enabled** prominently for each affected client on the Integrations dashboard.
- Apply normal retry limits, deadlines, and cancellation to simulated outcomes. Respect a simulated `Retry-After`. Only a bearer challenge with `invalid_token` can trigger [token renewal and an eligible replay](spec-common-utilities-access-tokens.md#failures-and-retries).
- A simulated rejection can exercise one real renewal for the affected request. It must never invalidate a shared token for other consumers. Verify that Broadcasting can still use the same token registration while the simulated request runs.
- Always bypass chaos for manual and scheduled health checks, OAuth discovery, token acquisition and renewal, and secret retrieval. Health checks must still reach the configured endpoint when simulated failures open the application client's circuit.
- [Broadcasting](spec-common-utilities-access-tokens.md#broadcasting-http-transport) never supports chaos. Its named HTTP transport bypasses every simulation, even when configuration explicitly targets that client. Excluded requests never advance rule counters.

Verify that `First(2)` with `503` and the default resilience policy sends a single `GET` to the partner on attempt three. Test an injected delay longer than the attempt timeout, repeated failures that open the circuit, and a simulated token rejection followed by one real renewal. With an always-failing rule, confirm that a manual check and a scheduled check can still succeed. Target the Broadcasting client with the same rule and verify normal delivery with zero injections.

## Diagnostics

As an operator, I want to tell whether a partner call failed, recovered after retries, or stopped before reaching the partner.

### HTTP Clients tab

Show one entry per registered client on the [Integrations dashboard](spec-common-utilities-access-tokens.md#integrations-dashboard). Read the same status snapshots in hosts without a dashboard. Viewing status never sends a request, resolves credentials, or advances a chaos rule.

| Area | Per-client details |
| --- | --- |
| Configuration | Client name, sanitized base address, timeout, and enabled features |
| Authentication | Effective scheme, **Bearer disabled** or **Configuration error** when applicable, and [dependency links](spec-common-utilities-access-tokens.md#dependency-links) to certificates, tokens, and authorized key details on the [Secrets page](spec-common-utilities-secrets.md#secrets-dashboard) |
| Server trust | System trust, named private roots, or a prominent **Server certificate validation disabled** warning |
| Traffic | Logical request count, success rate, mean duration, and 95th percentile duration for the displayed time window |
| Failures | HTTP status distribution, timeouts, network errors, and credential failures |
| Resilience | Retry and recovery counts, circuit breaker state, and throttling |
| Chaos | **Chaos enabled** indicator, sanitized rule summaries, and injection counts by simulation type |
| Health | Check state, latest outcome, UTC completion time, duration, and next scheduled check when applicable |
| History | Most recent 50 logical request outcomes per client by default, with a configurable limit |

Record one history entry per completed logical request. Include its UTC completion time, method, final status or safe failure category, elapsed time, attempt count, and any simulated outcomes. Evict the oldest entry when the limit is reached. Calculate traffic statistics over the displayed time window independently of history retention.

### Metrics and logging

Use the existing [`IMetricsService`](../../src/Common.Utilities/Metrics/MetricsService.cs) and `bdk` meter for `WithMetrics()`. Keep metrics, structured logs, and diagnostics available independently of the dashboard. Show time-series charts on the **Diagnostics** tab with units and time windows.

- Count each application request once by final outcome. Measure its total duration across authentication, retries, and delays. Record attempts and their durations separately. A failure during credential resolution can end a request with zero API attempts.
- Distinguish transient retries, authentication replays, and successful recoveries. Record timeouts, network errors, throttling, and circuit breaker transitions. Track health checks and token acquisition separately from application traffic.
- Identify simulated attempts by type and mark requests affected by chaos. Keep synthetic failures separate from partner failures, including when a later attempt succeeds.
- Use bounded metric tags for method, status class, outcome, and simulation type. Keep client names in per-client snapshots and correlated structured logs. Exclude correlation IDs from metric tags.
- Use `ILogger<T>` and the request correlation ID to associate attempts with the final outcome. Exclude credentials, headers, bodies, sensitive URL components, and raw exception text from all reporting. Apply the same rules to configured chaos responses.

Verify that two simulated `503` responses followed by a real `200` produce one successful request, three attempts, two retries, one recovery, two injected failures, and zero partner failures. A subsequent health check must leave these counts unchanged. Complete 51 requests on one client and confirm that the default history retains the latest 50 without displacing another client's entries. Check the same observations with the dashboard disabled and test every output for disclosure using recognizable synthetic credentials.
