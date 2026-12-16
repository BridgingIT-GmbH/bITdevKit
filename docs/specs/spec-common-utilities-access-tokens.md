---
created: 2026-12-13
status: implemented
---

# AccessTokens and outbound HTTP authentication

See the [Access Tokens guide](../common-utilities-access-tokens.md) for registration, renewal, and certificate binding examples.

Backend applications can request an access token by purpose and use it with an HTTP client, SMTP transport, or custom consumer. The application acts as itself. User tokens, inbound token forwarding, interactive sign-in, and delegated access are outside scope.

## Independent features

Customers can use [Certificates](spec-common-utilities-certificates.md), [Secrets](spec-common-utilities-secrets.md), AccessTokens, and [HTTP Clients](spec-common-utilities-http-clients.md) independently. The [Integrations dashboard](#integrations-dashboard) links to the separate [Secrets page](spec-common-utilities-secrets.md#secrets-dashboard) when available. API and instrument names are proposals.

- `Common.Utilities` provides named access tokens and extensions for named and typed HTTP clients. Direct consumers need neither ASP.NET Core nor an HTTP client registration for the external API.
- `Common.Secrets` supplies the optional provider for `WithClientSecretFromSecrets`. A token registration with a direct credential works with `Common.Utilities` alone.
- `Infrastructure.Azure` provides optional [Azure credentials](#azure-credentials) for token acquisition and Key Vault access for certificates and secrets. Enable each independently. Keep Azure SDK dependencies out of `Common.Utilities`.
- In `Application.Notifications`, expose `WithAccessToken(name)` for SMTP OAuth2 through an adapter for [`INotificationSmtpTokenProvider`](../../src/Application.Notifications/SmtpNotificationTransport.cs). Preserve existing customer implementations and keep SMTP protocol handling in that package.
- Background jobs, application services, and custom integrations can inject `IAccessTokenProvider` directly. The [Broadcasting HTTP transport](#broadcasting-http-transport) uses the same outbound authentication extensions as customer applications.

## Named access tokens

Use `AddAccessTokens` with fluent registration, configuration, or both. Modules can contribute registrations. Compare logical names case-insensitively. Explicit fluent settings take precedence over configuration for the same name. [Report conflicting definitions](#startup-validation) at the same precedence without choosing a winner. Each name identifies one token purpose with fixed scopes, a separate cache entry, and its own status. Consumers can share a registration. Reject unknown names and ad hoc token requests before contacting a source.

Expose the token value, type, and expiration to the caller. Redact token values and credentials from diagnostic output.

| Source | Credential or input |
| --- | --- |
| OAuth2 client credentials | Client secret supplied through a configured reference or code |
| OAuth2 client credentials with a signed assertion | Named certificate with a private key for `private_key_jwt` |
| OAuth2 client credentials with mutual TLS | Named client certificate for the token endpoint |
| [Azure credentials](#azure-credentials) | System-assigned or user-assigned managed identity, federated workload identity, or an application-supplied Azure credential |
| Configuration | Existing application access token |
| Factory | Asynchronous function with dependency injection |
| Custom provider | Application-defined token source |

Keep the OAuth2 implementation independent of any particular identity provider. A secret-based registration works without Certificates. Resolve a [named client secret](spec-common-utilities-secrets.md#consumers) at acquisition or renewal. Keep direct client secret configuration available. When a registration requires a certificate, acquire it by name and follow the [lease and ownership rules](spec-common-utilities-certificates.md#certificate-ownership).

### Environment-specific registration

As a developer, I want to run the same client against a local stub, a development issuer, or a deployed API without changing the calling code.

Support `Enabled(bool)` on each named registration. Default to enabled. Let the host supply the condition. For example, a host using [DevKit's local development check](../../src/Presentation/EnvironmentExtensions.cs) can skip token acquisition locally while keeping it enabled in hosted development.

```csharp
builder.Services.AddAccessTokens(tokens => tokens
    .Add("shipping", t => t
        .Enabled(!builder.Environment.IsLocalDevelopment())
        .WithManagedIdentity()
        .WithScopes("api://shipping/.default")));
```

- Hosts can also use `builder.Environment.IsDevelopment()` or bind `AccessTokens:shipping:Enabled` through configuration. Resolve the effective settings at startup. DevKit never infers an environment or changes the host's [authentication policy](#authentication-defaults).
- To use a development issuer, keep `shipping` enabled and select [OAuth client credentials](#oauth-discovery-and-client-authentication) in the development configuration and managed identity in the deployment configuration. Keep the same consumer name. Validate only the selected source. Never try another source after a failure.
- A disabled registration needs no issuer, scopes, Azure setup, secret, or certificate. Skip source validation, credential creation, discovery, acquisition, and background renewal. Show **Disabled** on the Access Tokens tab, disable acquisition actions, and exclude the registration from health. Direct requests return a typed disabled result without contacting a source.
- Verify that the same application starts locally without Azure settings, uses only the configured issuer when development OAuth is selected, and uses only managed identity when deployed. Disabling one registration must leave other registrations active.

### Disabled tokens on HTTP clients

Keep the client registration identical across environments. The named token's `Enabled(false)` setting is enough to omit bearer authentication unless the client requires authentication.

```csharp
builder.Services.AddHttpClient("shipping")
    .Configure(c => c
        .WithAccessToken("shipping")
        .WithResilience());
```

| Named token | Default HTTP client | HTTP client with `RequireAuthentication()` |
| --- | --- | --- |
| Enabled and usable | Attach the bearer token. | Attach the bearer token. |
| Explicitly disabled | Omit the bearer header. Skip acquisition, renewal, and token replay. | Log a configuration error and block the client's requests. Keep the host running. |
| Unknown name or invalid registration | Block the request. | Block the request. |
| Acquisition failed and no usable token remains | Block the request. | Block the request. |

Preserve destination checks, TLS validation settings, and independently configured client certificates. The switch affects only the HTTP bearer handler. Direct provider requests still return a typed failure for a disabled name. An SMTP transport configured for OAuth must never send anonymously.

Verify the same client against a development stub with the token enabled and disabled. A client with a disabled token sends no bearer header and makes no token calls, even after a `401`. Call `RequireAuthentication()` on the client and verify that the host starts, the client logs an error, and the stub receives no request. Repeat with a misspelled name and an issuer outage for both clients. Neither failure permits anonymous access.

### OAuth discovery and client authentication

Each enabled OAuth registration uses the client credentials grant. Choose exactly one endpoint source. Use `WithAuthority(issuer)` for discovery or `WithTokenEndpoint(url)` to contact a known token endpoint directly. Mark conflicting or missing endpoint settings as [configuration errors](#startup-validation). Support the same choices through configuration.

```csharp
services.AddAccessTokens(tokens => tokens
    .Add("shipping", t => t
        .WithAuthority("https://identity.example.com")
        .WithClientId("shipping-service")
        .WithClientSecretFromSecrets("shipping-secret")
        .WithTrustedCertificateAuthority("identity-ca")
        .WithScopes("shipping.read")));
```

`WithClientSecretFromSecrets(key)` reads one text value from the host's [Secrets provider](spec-common-utilities-secrets.md#consumers) at acquisition or renewal. A token cache hit needs no secret lookup.

If a required credential returns [`SecretsNotReady`](spec-common-utilities-secrets.md#ef-core-database-readiness), fail the acquisition promptly without sending a token request. Preserve the [rules for a usable cached token](#failures-and-retries). Allow the next acquisition once Secrets is available without restarting the host.

- Support [OAuth authorization server metadata](https://www.rfc-editor.org/rfc/rfc8414.html#section-3) and [OpenID Connect discovery](https://openid.net/specs/openid-connect-discovery-1_0.html#ProviderConfig). Fetch metadata on demand without client credentials. Require the returned issuer to match the configured issuer exactly, including its path. Reject a missing or invalid token endpoint.
- Accept a discovered endpoint on the issuer's origin or another origin explicitly trusted for this registration. Apply the [transport rules](#authentication-defaults) and [destination checks](#http-client-authentication) before sending credentials. Never follow a redirect with credentials or downgrade HTTPS.
- Cache validated metadata separately from tokens per host, issuer, discovery protocol and [effective server trust](#oauth-server-trust). Share concurrent lookups only within that scope. Respect cache expiry and validate refreshed metadata before use. Enforce each registration's own destination and authentication policy even on a metadata cache hit. Explicit endpoints skip discovery entirely.
- For a client secret, default to [`client_secret_basic`](https://www.rfc-editor.org/rfc/rfc6749.html#section-2.3.1). Allow explicit `client_secret_post` for providers that read credentials from the form body. For certificate authentication, select either `private_key_jwt` with a named signing certificate or mutual TLS with a named client certificate. Keep [token binding](#cache-and-renewal) a separate choice.
- Use only the selected method. If metadata explicitly excludes it or authentication fails, return a [sanitized failure](#public-results). Never try a different method. Apply the existing [renewal policy](#failures-and-retries) to any cached token.

Verify discovery with both protocols and a path-based issuer. Test metadata reuse and expiry, an issuer mismatch, a redirect, and an unapproved token origin. Confirm that rejected destinations receive no credentials. Exercise each authentication method and verify that a failed Basic request never triggers a form submission. Use explicit `client_secret_post` with the [development identity provider's form-based token endpoint](../../src/Presentation.Web/IdentityProvider/FakeIdentityProviderEndpoints.cs). Test it through discovery and with an explicit endpoint while discovery is unavailable.

### OAuth server trust

Each named OAuth registration uses one server trust policy for discovery, token acquisition and renewal, including an explicit token endpoint. No separate HTTP client registration is required. Discovery sends no client credentials, including client certificates. Keep API credentials and trust settings independent. Exclude all three operations from [chaos testing](spec-common-utilities-http-clients.md#execution-and-exclusions).

- Default to operating system trust. Call `WithTrustedCertificateAuthority(name)` once per [named private root](spec-common-utilities-certificates.md#partner-trust) or set `AccessTokens:shipping:TrustedCertificateAuthorities`. When explicitly configured, trust only the selected roots. Approve the token endpoint's origin separately.
- Apply [root rotation](spec-common-utilities-certificates.md#rotation-by-integration) automatically. Revalidate discovery metadata under the updated trust policy before reusing it. Keep existing usable tokens subject to the [normal renewal rules](#cache-and-renewal).
- Allow an explicit `IgnoreServerCertificateValidation()` or `AccessTokens:shipping:IgnoreServerCertificateValidation` for development. Default to `false`. Apply [fluent precedence](spec-common-utilities-http-clients.md#authentication-precedence). Warn at startup and show **Server certificate validation disabled** on the Access Tokens tab. Keep issuer and destination checks in force. When `RequireHttps()` and the bypass are both enabled, apply the [startup validation rules](#startup-validation) before any discovery or token request.

Use the same issuer with two registrations. Verify that a registration validating the server cannot reuse metadata fetched with validation disabled. Rotate the issuer root during use and verify that new discovery and token requests use the replacement while an API client with a different root keeps its connections. Repeat with an explicit token endpoint and confirm zero discovery requests.

### Azure credentials

Provide the same credential choices in `Infrastructure.Azure` for named tokens, [Key Vault certificates](spec-common-utilities-certificates.md#credentials-and-loading), and [Key Vault secrets](spec-common-utilities-secrets.md#azure-key-vault-provider). Each integration selects its own application identity. A Key Vault provider can use these options without registering AccessTokens.

| Builder | Application identity |
| --- | --- |
| `WithManagedIdentity()` | [System-assigned managed identity](https://learn.microsoft.com/en-us/dotnet/api/azure.identity.managedidentityid?view=azure-dotnet) |
| `WithManagedIdentity(clientId)` | User-assigned managed identity selected by client ID |
| `WithWorkloadIdentity()` | [Federated workload identity](https://learn.microsoft.com/en-us/dotnet/api/azure.identity.workloadidentitycredential?view=azure-dotnet) from the host's workload settings |
| `WithAzureCredential(credential)` | Application-supplied [Azure SDK `TokenCredential`](https://learn.microsoft.com/en-us/dotnet/api/azure.core.tokencredential?view=azure-dotnet) |

Support the same selection through configuration. For a custom credential, refer to an instance supplied by the host. Keep Azure types inside the Azure package. [Reuse credential instances](https://learn.microsoft.com/en-us/dotnet/azure/sdk/authentication/best-practices#reuse-credential-instances) across requests and renewals. Keep token caches scoped to the registration and its scopes.

Use the selected credential exclusively. DevKit never switches to another identity or an interactive sign-in on failure. Return a sanitized [DevKit result](#public-results) and report the outcome through the consuming feature's logs, metrics, and diagnostics. Treat a call to the credential as one source attempt even when the SDK serves a cached token.

Verify each identity choice with a controlled credential. Check the requested scopes, instance reuse, cancellation, and failure handling. Run each Key Vault provider without AccessTokens. Confirm a denied request never invokes another credential and no token or assertion reaches diagnostics.

## Public results

All new public service and provider operations follow [DevKit Results](../features-results.md). Return `Result<T>` for a value and `Result` for an operation with no payload. Apply the same rule to custom token sources and factories.

| Operation | Awaited result |
| --- | --- |
| `IAccessTokenProvider.GetAsync(name, cancellationToken)` | `Result<AccessToken>` |
| Forced renewal | `Result<AccessToken>` |
| Invalidation | `Result` |

Represent unknown registrations, unavailable credentials, source failures, timeouts, and unusable tokens as failures with typed, sanitized errors. A failed result must never carry a token. Caller cancellation propagates as `OperationCanceledException`. Keep `GetRequiredAsync` as an opt-in extension outside the provider interface that unwraps `GetAsync` using `ThrowIfFailed()`.

Preserve the signatures of `HttpClient` and the existing SMTP interface. Translate failures at those boundaries and stop the authenticated operation. Test both direct callers and adapters with a failed acquisition. Verify that no API request or mail is sent and no token or secret appears in the error.

## Authentication defaults

Use the same defaults in local and hosted development. Each registration selects its own endpoint, authentication method, and trust settings. Apply those requirements before sending credentials, including when another caller has already cached a token. Leave unrelated registrations, application authentication, and dashboard permissions unchanged.

| Concern | Default | Fluent configuration |
| --- | --- | --- |
| HTTP clients | Allow anonymous requests and explicit development credentials. | `RequireAuthentication()` requires a method, nonblank credentials and enabled token references. A required credential cannot be omitted from a health check. |
| OAuth client secrets | Preserve explicitly empty development values. Failed lookups block acquisition. | Set `allowEmpty: false` on the chosen client secret method to reject blank values on every acquisition. |
| HTTP transport | Honor the configured scheme. Validate server certificates unless explicitly bypassed for development. | `RequireHttps()` requires a verified HTTPS connection. On an HTTP client it also checks the configured OAuth issuer. Apply it directly to the token registration to cover all callers. |
| SMTP | Use `StartTls` unless another connection mode is configured. Anonymous relays are supported. | `RequireAuthentication()` requires authenticated TLS, nonblank passwords and a verified HTTPS issuer for managed OAuth. |
| Broadcasting | Discover anonymous and shared-secret development nodes. Always honor configured trusted origins. | `RequireAuthentication()` requires nonblank credentials and approved peers. `RequireHttps()` applies to both directions. |
| [Managed secret storage](spec-common-utilities-secrets.md#encryption-at-rest) | Allow plaintext with a warning when encryption and keys are omitted. | `WithEncryption(true)` requires usable key material and rejects plaintext outside migration. |

Use disposable test credentials on plain HTTP. Anyone able to read that traffic can recover the credentials. Use TLS for [OAuth token requests](https://www.rfc-editor.org/rfc/rfc6749.html#section-3.2) and [bearer tokens](https://www.rfc-editor.org/rfc/rfc6750.html#section-5.3). Mutual TLS always requires a TLS connection and the selected client certificate. Never downgrade an HTTPS connection. A client-specific server validation bypass does not carry over to token acquisition.

Keep the selected authentication method in force. A configured empty value differs from a failed credential lookup. If a provider rejects the credentials, a token is unusable, or a required certificate cannot be acquired, stop the dependent operation. Never retry anonymously or switch to a weaker method. Apply the [token renewal rules](#failures-and-retries) when a usable token is already cached.

### Startup validation

AccessTokens and its authentication adapters must never stop host startup. After all modules have contributed their settings, validate static configuration and consumer references without contacting providers. Check dynamic values when resolved.

- Log one structured `Error` per configuration issue with the affected registration, consumer name when applicable, and a safe reason. Show **Configuration error** in the affected feature and Diagnostics. Never include credentials. An intentionally disabled token is a normal configuration state unless the client requires authentication.
- For an invalid token definition, block acquisition and renewal for that name. For an incompatible consumer, block only that use of the token. Keep unrelated registrations, clients, and diagnostics available. Never convert a configuration error to `Enabled(false)`.
- Return a typed failed result from the provider. At transport boundaries stop the affected operation before sending credentials or traffic. Deny access to a misconfigured broadcast receiver. Preserve the existing contracts for callers and never retry anonymously.
- Check [circular dependencies](#circular-dependencies) visible in the selected registrations. A pending [EF Core database](spec-common-utilities-secrets.md#ef-core-database-readiness) is temporary unavailability and does not indicate a cycle.

Run the same checks on loopback and on a hosted development hostname.

- Use an empty API key, a Basic username with an empty password, and a mock token issuer that accepts a blank secret. Check that the defaults preserve empty values. Repeat with `RequireAuthentication()` for the HTTP client and `allowEmpty: false` for the token credential. Verify rejection before dispatch. Repeat with an issuer that rejects the secret and verify that the API receives no request.
- Use an anonymous development SMTP relay, then call `RequireAuthentication()` and verify rejection of anonymous or plaintext delivery. With OAuth2 selected, preserve the [SMTP identity and provider checks](../../src/Application.Notifications/Builder/NotificationRegistrationExtensions.cs). Verify that a failed token lookup prevents the send with either relay configuration.
- For SMTP configured with managed credentials, verify that [notification readiness](../../src/Application.Notifications/NotificationsHealthCheck.cs) reports the last observed authentication outcome without resolving a secret, loading a certificate or acquiring a token. Show **Not tested** until authentication has been attempted. Keep active authentication tests explicit.
- Select mutual TLS and remove the certificate. Verify that no client permits a request without it. Restore the certificate and verify successful delivery.
- Require HTTPS on one client and verify its siblings keep their settings. Repeat with configuration and explicit fluent overrides from modules in both registration orders.
- Point two clients at one token registration with an HTTP development issuer. Require HTTPS on one client. Confirm that the host starts and reports a configuration error for that client before token lookup. Let the other client cache a token. The HTTPS requirement must still prevent reuse by the first client. Configure a verified HTTPS issuer and verify that both clients can share the token.
- Register conflicting definitions at the same precedence in both orders. Verify that the host starts, the error appears once, neither source is called, and an independent registration works. Repeat with a missing OAuth endpoint and a missing token reference.

### Circular dependencies

Keep the check in `Common.Utilities`. At startup, follow explicit references without calling providers. At runtime, track only the active chain of lookups by feature and name. If a custom provider or factory requests an entry already active in that chain, stop before invoking it again or waiting on its own work. Independent callers can still share a load. No central registry or customer configuration is needed.

Return a typed `CircularDependency` failure through the [existing result contract](#public-results). Skip retries and report the sanitized chain once in the error log and Diagnostics. Keep the host and unrelated registrations running.

Test a custom Secrets provider that calls an HTTP client requiring the token currently being acquired. Verify immediate failure with no recursive provider call, outbound request or retry. Two independent requests for the same token must still share one acquisition.

### Secret rotation

Resolve configuration references at the point of use. Read API keys and Basic passwords for each outbound request, OAuth client secrets for each token acquisition or renewal, and Broadcasting shared secrets for each send and receiver check. Use one consistent value throughout an operation. Existing clients pick up changes to the referenced values without a restart. A literal supplied in code, including a string read once during startup, stays fixed.

Apply the effective authentication requirements to each new value. A failed lookup must never select anonymous access. Preserve the [Broadcasting shared-secret defaults](#development-defaults-and-production-controls) for deliberately empty settings. Changing an OAuth client secret leaves a usable bearer token in the cache until the next acquisition.

For credentials obtained through [Secrets](spec-common-utilities-secrets.md#refresh-and-availability), resolve the key at the same point of use. Do not retain a second copy of the credential between operations. The Secrets provider invalidates local entries after writes and observes changes from other hosts on the next provider read.

Change each referenced value with the host running. Verify that the next operation after a configuration reload or local service write uses the replacement. For changes through another host, verify the cache deadline. Check that invalid required values stop the affected operation and that a valid replacement allows recovery. Ensure neither value appears in diagnostics.

## HTTP client authentication

The [HTTP Clients specification](spec-common-utilities-http-clients.md) covers client registration, resilience, and external API health checks. The authentication and token replay rules here also apply to those clients.

Each named or typed `HttpClient` can combine an API key, mutual TLS and one `Authorization` scheme (bearer or HTTP Basic). Each also works alone. API keys and Basic authentication work without AccessTokens. Keep the token endpoint's authentication separate from the API's authentication.

Apply [fluent precedence](spec-common-utilities-http-clients.md#authentication-precedence) first. A fluent credential replaces a configured credential for the same method or header. Never resolve a displaced credential or use it as a fallback. Reject competing writers that remain at the same precedence, including Basic plus bearer or an API key targeting an occupied header. Apply the [startup validation rules](#startup-validation) to the affected client. Test that an API key, bearer token and client certificate reach the same approved destination and that a conflicting setup sends no request.

Apply the [authentication defaults](#authentication-defaults) separately to the token endpoint and the API. Scope credentials to the configured `BaseAddress` origin and any additional origins explicitly trusted for that client. Match the scheme, host, and effective port of the resolved destination before sending a request. Reject other destinations and disable automatic redirects by default. Verify these rules with an absolute URI pointing to another host, a changed port, an HTTP downgrade, and a redirect to a second test server. Confirm that the second server receives no credentials.

### Broadcasting HTTP transport

Migrate the [combined authentication interface](../../src/Presentation.Web/Broadcasting/BroadcastHttpAuthentication.cs) to separate sender and receiver responsibilities. Keep this integration in `Presentation.Web`. Preserve the [Broadcasting core](../../src/Common.Utilities/Broadcasting/BroadcastService.cs), local delivery, registry discovery, envelope format, and duplicate protection. Custom authentication moves to outbound client configuration and a dedicated receiver policy.

#### Development defaults and production controls

Keep the [existing Broadcasting defaults](spec-common-utilities-broadcasting.md#security). Two nodes can communicate over HTTP on a developer machine or across a hosted development network without an identity provider, certificates, or trusted origin configuration.

| Host configuration | Behavior |
| --- | --- |
| `WithHttpTransport()` | Allow anonymous broadcasts by default. No extra opt-in is required. |
| `SharedSecret(value)` | Preserve the existing header format and exact matching rules, including empty development secrets. |
| `RequireAuthentication().RequireHttps()` | Require authenticated sending and receiving, HTTPS, and trusted peers. For anonymous configuration or a missing, empty, or whitespace-only shared secret, [log the error and block the affected HTTP transport](#startup-validation). Keep local delivery available. |
| Broadcasting disabled or local delivery only | Require no HTTP credentials and expose no HTTP receiver. |

Preserve the exact UTF-8 bytes of a configured shared secret, including whitespace. By default, `SharedSecret()` and a missing value both mean an empty secret. Continue to use the Base64-encoded `X-Bdk-Broadcast-Key` header and fixed-time comparison. A missing or empty header matches an empty configured secret. Reject malformed, duplicate, or mismatched values before reading the payload. An empty secret provides no proof of peer identity. Keep this header contract specific to Broadcasting.

#### Shared-secret rotation

Each node uses one active secret for both sending and receiving. All nodes communicating by shared secret within a scope use the same value. Each node picks up [credential changes](#secret-rotation) independently. When using Secrets, different cache deadlines can briefly leave nodes with different values. Broadcasting accepts only the current value on that node and coordinates no rollout.

Start two nodes with the same secret and verify delivery in both directions. Change the configuration on one node. While the values differ, verify that both receivers reject remote broadcasts before reading the payload. Update the second node and verify that new broadcasts succeed without restarting either node. Do not replay rejected broadcasts.

#### Sender and receiver

- Configure the [named sending client](../../src/Presentation.Web/Broadcasting/HttpBroadcastTransport.cs) with the shared HTTP authentication extensions. Reuse acquisition, renewal, certificate rotation, diagnostics, and metrics. Keep credentials out of envelopes and registry records.
- Always exclude Broadcasting from [HTTP chaos testing](spec-common-utilities-http-clients.md#execution-and-exclusions). No client setting can enable simulated failures or delays for broadcast delivery.
- Validate the advertised receiver address before attaching credentials or opening a connection. Never follow redirects. Honor any configured origin list even for anonymous and shared-secret peers. Without an explicit origin or authentication requirement, use the existing discovery rules. Only use a development secret in this configuration because a registry entry can direct a sender to another peer.
- Require independent destination approval when `RequireAuthentication()` is set and for API keys, Basic authentication, bearer tokens, and client certificates sent to discovered peers. Registry membership alone cannot authorize these destinations. Static deployments configure trusted origins. Dynamic deployments can supply an `IBroadcastPeerTrustPolicy` that evaluates the peer and resolved destination against a trusted source independent of the registry. A denied or failed check stops delivery to that peer.
- Enforce the selected [receiver](../../src/Presentation.Web/Broadcasting/BroadcastingEndpoints.cs) authentication and authorization before reading the body. A token must authorize the sending application to broadcast to this audience. When both a token and a client certificate are required, verify both. Preserve the host's default authentication and access rules for unrelated endpoints.
- Keep each remote delivery within its existing timeout and the remaining envelope lifetime, including time spent waiting for credentials. Do not automatically replay a broadcast POST after token rejection.
- If local credential resolution blocks delivery before dispatch, record the failure in sender diagnostics. Leave the peer's [reachability history](../../src/Common.Utilities/Broadcasting/BroadcastService.cs) unchanged. Verify that repeated local failures neither deactivate the peer nor reset an existing failure count.

Retain the [two-node localhost tests](../../tests/Presentation.UnitTests/Web/Broadcasting/BroadcastingHttpTests.cs) and repeat them with distinct hosted development names. Cover anonymous delivery, a missing or empty secret, exact whitespace matching, and a non-empty development secret. Repeat with `RequireAuthentication().RequireHttps()` and verify rejection of anonymous configuration, blank secrets, and HTTP delivery on both networks. Confirm that disabled Broadcasting still starts without credentials.

Test two nodes using a named token registration on the sender and a dedicated receiver policy. Confirm that invalid credentials prevent deserialization and dispatch, that an unrelated application identity cannot authorize a broadcast, and that local delivery requires no outbound credentials.

With peer approval required, test a registry entry whose origin changes between broadcasts. Verify that a newly advertised, untrusted origin receives no request. Repeat with an approved dynamic peer, a failing trust policy, and a redirect from a trusted peer. Other trusted peers must still receive their deliveries.

## Cache and renewal

Use the issuer's expiration when available. For a fixed token, configure `ExpiresAt` or calculate it from `IssuedAt` plus `Lifetime`. Only a provider issuing fresh tokens without expiration metadata can measure a configured `Lifetime` from acquisition. Require a positive lifetime and return a sanitized failure if expiration cannot be determined. Verify that rereading a fixed token or restarting the host leaves its expiration unchanged.

Acquire tokens on demand. Cache them in memory per name and host. No distributed cache or dependency on `Application.Caching` is required. Renew on the first request within the final 10% of the token lifetime, capped at five minutes. Allow proactive background renewal as an opt-in. Expose explicit invalidation and forced renewal.

Share one acquisition per name across concurrent callers. Apply a 30-second timeout to the source attempt. Cancellation ends only the caller's wait. Never return an expired token. For the [OAuth2 client credentials grant](https://www.rfc-editor.org/rfc/rfc6749.html#section-4.4.3), obtain a new token using the configured credentials.

An ordinary bearer token remains usable until renewal when its acquisition credential rotates. The next acquisition uses the current credential. For explicitly [certificate-bound tokens](https://www.rfc-editor.org/rfc/rfc8705.html#section-3), present the same certificate to the token endpoint and API. Invalidate the bound token on certificate replacement and acquire its replacement before the next API request. Verify that a late acquisition cannot publish a token bound to the retired certificate.

## Failures and retries

If initial acquisition fails, fail the dependent operation before sending it. If renewal fails, keep serving the cached token only while it remains valid, has not been rejected, and still matches any required certificate binding. Retry renewal with exponential backoff except for [circular dependencies](#circular-dependencies). Stop serving the token at expiration. Never send an unauthenticated request as a fallback.

On an [HTTP 401 Bearer challenge with `invalid_token`](https://www.rfc-editor.org/rfc/rfc6750.html#section-3.1), invalidate only the token used by that request and obtain a replacement. A late rejection must leave a newer cached token intact. Concurrent rejections of the same token share one acquisition. Pass through other 401 responses and all 403 responses without renewing.

By default, replay only bodyless `GET` and `HEAD` requests after obtaining a replacement. Other replayable requests require explicit opt-in. Never replay streaming content. Return the original response when replay is disallowed. Limit authentication retries to one per operation. If the replacement is also rejected, invalidate it and return that response without another attempt.

Verify that a failed renewal followed by expiration stops outgoing requests. Test concurrent rejections, a delayed rejection after successful renewal, and a second rejection on replay. Confirm that a streaming upload reaches the API at most once.

## Acquisition logging

Use structured `ILogger<T>` events for the entire lifecycle, including successful operation. Assign an attempt ID to each source call so operators can match its start and completion even when several callers share the work. Include the registered logical name, source kind, operation, trigger, and correlation ID when available.

| Level | Events and fields |
| --- | --- |
| Debug | Cache hit or miss, entry into the renewal window, joining an existing attempt, and cancellation of an individual wait |
| Information | Start of each acquisition or renewal, successful completion with elapsed milliseconds and known UTC expiration and next renewal time, explicit invalidation, and first recovery after a failure |
| Warning | Token rejection, failed renewal while a usable token remains, and scheduled retry with its delay |
| Error | Failed acquisition or renewal with no usable token remaining |

Log one start and one completion per source attempt. Include elapsed time and a safe reason code on unsuccessful completion. A cancelled wait cannot turn a shared success into a failure. Record the first successful attempt after failure as a recovery once.

Follow [OWASP logging guidance](https://cheatsheetseries.owasp.org/cheatsheets/Logging_Cheat_Sheet.html#data-to-exclude). Exclude tokens, assertions, API keys, credentials, raw headers, request and response bodies, and unsanitized provider errors at every log level. Test with recognizable synthetic secrets in both successful and failing responses. Capture structured fields as well as rendered messages. Verify that cache hits produce no source events and that ten callers sharing a successful renewal produce one start and one successful completion.

## Metrics

Use DevKit's [`IMetricsService`](../../src/Common.Utilities/Metrics/MetricsService.cs) and the existing `bdk` meter. Distinguish requests from consumers and attempts made against a token source.

| Proposed instrument | Type | Measurement |
| --- | --- | --- |
| `access_tokens_requests` | Counter | Requests by outcome, including cache hits, cancelled waits, and failures |
| `access_tokens_acquisitions` | Counter | Source attempts by initial acquisition or renewal, trigger, and outcome |
| `access_tokens_acquisition_duration` | Histogram | Milliseconds per source attempt, including failed and timed-out renewals |
| `access_tokens_invalidations` | Counter | Invalidated cache entries by reason, including explicit invalidation and certificate rotation |
| `access_tokens_rejections` | Counter | Explicit invalid-token responses from an API |
| `access_tokens_retries` | Counter | Renewal retries and authenticated HTTP replays, distinguished by operation |
| `access_tokens_recoveries` | Counter | First successful acquisition or renewal after a failure for a registration |

Use bounded tags for source kind, operation, trigger, reason, and outcome. Distinguish on-demand, background, forced, and rotation-triggered renewal. Exclude credentials, tokens, registration names, client IDs, scopes, URLs, certificate identifiers, and exception text. Collecting metrics must never acquire a token.

With a controlled clock, start ten callers together inside the renewal window. Expect ten requests, one renewal attempt, and one duration measurement. Repeat with a timeout and verify one failed renewal. Verify that cancelling a caller does not increment the renewal failure count. Check that the provider works with metrics disabled.

## Token health

Follow the [certificate failure policies](spec-common-utilities-certificates.md#failure-policies) for `Required` and `Optional` registrations. Default to `Required`. Both policies reject dependent operations when acquisition fails and no usable token remains. Readiness reports the worst observed condition across registrations without fetching a token.

If an [unavailable secret](spec-common-utilities-secrets.md#unavailable-secrets) blocks acquisition or renewal before contacting the issuer, record a credential diagnostic. Exclude that lookup failure from token health. Keep the token's own expiration checks and any independent issuer failure in effect.

| Observed condition | Required | Optional |
| --- | --- | --- |
| Explicitly disabled or unused valid registration | Neutral | Neutral |
| Invalid enabled token definition | Unhealthy | Degraded |
| Usable token after successful acquisition or recovery | Healthy | Healthy |
| On-demand token expired between uses with no acquisition or renewal failure | Neutral | Neutral |
| Renewal failed while a usable token remains | Degraded | Degraded |
| Acquisition failed or the last usable token expired after a failed renewal | Unhealthy | Degraded |

A consumer configuration error belongs to that consumer. It must not change the health of a shared token or make a disabled token participate in health.

For both policies, let a nightly job's one-hour token expire between runs. The Access Tokens tab shows **Expired** and the registration contributes no severity to readiness. Verify that only the next consumer request triggers acquisition. Repeat with a failed acquisition, recovery, failed renewal, and expiration during retry backoff. Confirm that the Health tab and the aggregate check agree and that reading either leaves source call counts unchanged.

## Integrations dashboard

In `Presentation.Web`, let Certificates, AccessTokens, and HTTP Clients each enable one shared **Integrations** page and one compact overview card in the `bdk` group. Register the page, routes, and card once regardless of registration order. The card summarizes integration health and links to the page. Enabling the separate [Secrets page](spec-common-utilities-secrets.md#secrets-dashboard) alone registers neither the Integrations page nor its card.

Use five tabs. Follow the [Messaging tab navigation](../../src/Presentation.Web.Messaging/Dashboard/Pages/Index.cshtml) and [remembered views](../../src/Presentation.Web.Messaging/Dashboard/DashboardPageProvider.cs) patterns. Place the tabs below the refresh toolbar and outside refreshed content. Build links under the configured dashboard group. Keep the active tab, filters, and selection across refreshes. Explicit links to a dependency open the requested record even when the last visited tab differs.

| Tab | Operator view |
| --- | --- |
| Certificates | Show the [certificate catalog, timeline, detail dialog, and actions](spec-common-utilities-certificates.md#certificates-tab). Link each certificate to the named token registrations that use it. |
| Access Tokens | Show name, source, configured scopes, state, acquisition and expiration times, remaining lifetime, next renewal window, configured consumers and [OAuth server trust](#oauth-server-trust). Link to referenced certificates and distinguish trusted roots, assertion signing, mutual TLS and token binding. |
| HTTP Clients | Show [client configuration, authentication dependencies, traffic, failures, resilience, and recent outcomes](spec-common-utilities-http-clients.md#http-clients-tab). Highlight **Chaos enabled** for affected clients and show the latest [external API health check](spec-common-utilities-http-clients.md#external-api-health-checks). |
| Diagnostics | Show certificate loads, reloads, rotations, token acquisitions, cache hits, renewals, HTTP requests, external API tests, failures, retries, recoveries, and durations. Include sanitized secret lookup or refresh events affecting those integrations. Label chart units and time windows. Poll charts only while this tab is active. |
| Health | Show the current host's integration health, affected registrations, and links to the relevant details. Distinguish an unavailable check from a healthy check. Link to the [global Secrets provider check](spec-common-utilities-secrets.md#provider-health) for dependent integrations. Never count that check again under each consumer or include individual keys in health totals. |

Use each feature's status snapshots for the card, tabs, and detail dialogs. Distinguish **Not configured**, **Disabled**, and **Configuration error**. Refreshing a view must never resolve credentials, acquire a certificate or token, run a health check, or send an external API request.

Show disabled, unused, acquiring, valid, renewing, expired, and failed token registrations. Report current usability separately from the last renewal outcome. Keep recent attempt history bounded and timestamps in UTC. Show when the next renewal becomes eligible and whether renewal is on demand or scheduled. A failed renewal while the old token remains usable must be visible.

Provide `IAccessTokenStatusProvider` with `Result<AccessTokenStatus>` for one name and `Result<IReadOnlyList<AccessTokenStatus>>` for all names. Use immutable, credential-free snapshots for the page, card, and optional aggregate `AccessTokens` health check. An unused registration is neutral. Reading any of these views must never fetch a certificate, acquire or renew a token, or change usage counters. Keep status, health, logging, and metrics usable without the dashboard.

Apply the dashboard group's access rules to all routes, fragments, cards, and dialogs. Default to read-only. For token **Acquire**, **Renew**, **Invalidate**, and **Retry**, follow the [certificate operation safeguards](spec-common-utilities-certificates.md#operational-actions), including explicit enablement, authorization, antiforgery validation, and an audit record. Never send tokens, sensitive values, or raw provider responses to the browser, including after a successful operation.

### Dependency links

Show direct dependencies and known consumers in each detail dialog, with their own observed status and sanitized failure reason. Derive these links from the named registrations and available status providers. No central registry or graph view is needed. Keep secret browsing, value views, and secret operations on the [Secrets page](spec-common-utilities-secrets.md#secrets-dashboard).

Link only to enabled pages the operator may read. Enforce the destination's permissions on every request. If a target is unavailable, keep the current page usable without a broken link or restricted metadata. Opening a dependency never performs an operational action.

Verify direct links, remembered tabs, and refreshes under a custom dashboard path. Test each feature alone and in combination. Keep all five tabs accessible and distinguish an unregistered feature, an empty registry, missing measurements, and zero failures. Trace the HTTP client `shipping` to `shipping-token`, then to its signing certificate `shipping-client`, and finally to the key `shipping-pfx` on Secrets. Follow the consumer links back. Repeat with Secrets disabled and with access denied. Verify that neither case exposes key details or invokes the secret provider.

## Documentation during implementation

Document each feature independently and show how to combine them. Cover hosted and local development, per-registration requirements, token renewal, certificate rotation, diagnostics, and the migration from custom Broadcasting authentication to separate sender and receiver configuration. Verify the examples against the shipping APIs.
