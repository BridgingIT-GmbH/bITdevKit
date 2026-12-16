<img class="bdk-doc-icon" src="assets/features/http-clients.svg" width="32" height="32" alt="" align="right">

# HTTP Clients

> Configure a named or typed HTTP client once and use its authentication, destination rules, and diagnostics for calls to an external API.

[TOC]

## Overview

Add `.Configure(...)` to the `IHttpClientBuilder` returned by `AddHttpClient`. Your application keeps using `HttpClient` and `IHttpClientFactory`. Only clients you configure this way use DevKit's features.

Install `BridgingIT.DevKit.Common.Utilities`. Start with [a named client](#basic-usage), [choose authentication](#choose-authentication), or [test a health endpoint](#check-an-external-api).

## Challenges

A carrier can accept a shipment even when the response never reaches the caller. Retrying that request can create a second shipment. A failed credential lookup has a different effect. The carrier receives no request at all.

## Solution

The client checks the destination before it resolves credentials. You can enable retries for reads and opt in to write retries where the carrier recognizes an idempotency key. Diagnostics record each caller request separately from its attempts, including requests that stop before dispatch.

## Key Features

- Bind settings by client name, configure them in code, or combine both.
- Send an API key, Basic credentials, a bearer token, a client certificate, or a supported combination.
- Set one deadline across attempts, delays, and authentication.
- Test a configured health endpoint manually or on a schedule.
- Simulate failures on selected application requests and identify the affected attempts.

## Architecture

Use the same client name in code and configuration. For example, `services.AddHttpClient("shipping").Configure(configuration)` reads `HttpClients:shipping`.

| Task | What to use |
| --- | --- |
| Send requests | Inject `IHttpClientFactory` and call `CreateClient("shipping")`, or inject a [typed client](#configure-named-and-typed-clients). Dispose each response after reading it. |
| Check whether the API is reachable | Configure an endpoint and call [`IExternalApiCheck.TestAsync`](#check-an-external-api). |
| Investigate retries or rejected requests | Read [`IHttpClientStatusProvider.GetStatus("shipping")`](#diagnostics) without calling the API. |

## Use Cases

A shipping rate lookup can use a fixed development API key. A shipping partner that requires OAuth can use a [named application token](./common-utilities-access-tokens.md). A partner with a private certificate authority can use [named roots](./common-utilities-certificates.md) independently of the authentication method.

For a service that only needs the token itself, [request a token directly](./common-utilities-access-tokens.md#basic-usage). For delivery to registered application nodes, use [Broadcasting](./features-broadcasting.md#http-transport-security).

## Basic Usage

Use a .NET console host with `BridgingIT.DevKit.Common.Utilities` and `Microsoft.Extensions.Hosting`. Point the example at a test API that accepts the disposable key `development-only` and returns HTTP 200 for `GET /rates`.

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHttpClient("shipping")
	.Configure(client => client
		.WithBaseAddress("https://shipping.example.com/")
		.WithApiKey("development-only"));

using var host = builder.Build();
await host.StartAsync();
var factory = host.Services.GetRequiredService<IHttpClientFactory>();
using var shipping = factory.CreateClient("shipping");

try
{
	using var response = await shipping.GetAsync("rates");
	Console.WriteLine($"Shipping rates returned HTTP {(int)response.StatusCode}");
}
catch (OutboundRequestException error)
{
	Console.Error.WriteLine(error.Code);
}
catch (HttpRequestException)
{
	Console.Error.WriteLine("The shipping API could not be reached.");
}
catch (OperationCanceledException)
{
	Console.Error.WriteLine("The shipping request timed out or was cancelled.");
}

await host.StopAsync();
```

The test API receives `X-Api-Key` and the console prints `Shipping rates returned HTTP 200`. This client needs no Secrets, Certificates, or Access Tokens registration. For a deployed key, use a [credential reference](#choose-authentication).

Use `SendAsync`, `GetAsync`, or another asynchronous method on a DevKit client. Synchronous `Send` throws `NotSupportedException` before dispatch because credential lookup and destination checks run in the asynchronous pipeline.

## Configure named and typed clients

All three overloads return the original builder. Choose one form for the client. The configuration overloads take the host configuration root and read only `HttpClients:<builder.Name>`.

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

With settings alone, the example configures an anonymous client and a manual health check.

```csharp
services.AddHttpClient("shipping")
	.Configure(configuration);
```

With settings and code, the client retains the base address and health endpoint. Explicit assignments override corresponding settings, including `false`. Standard builder extensions such as [correlation ID propagation](./features-presentation-correlationid.md) can follow `Configure`.

```csharp
services.AddHttpClient("shipping")
	.Configure(configuration, client => client
		.WithResilience()
		.WithMetrics(false))
	.AddCorrelationIdPropagation();
```

With code alone, the client ignores the `HttpClients` section. The following typed client receives its configured `HttpClient` through constructor injection. To bind settings for this registration, pass the configuration root and use `HttpClients:ShippingClient`.

```csharp
services.AddHttpClient<ShippingClient>()
	.Configure(client => client
		.WithBaseAddress("https://shipping.example.com/")
		.WithHeader("Accept", "application/json")
		.WithTimeout(TimeSpan.FromSeconds(15)));

public sealed class ShippingClient(HttpClient client)
{
	public Task<HttpResponseMessage> GetRatesAsync(CancellationToken cancellationToken) =>
		client.GetAsync("rates", cancellationToken);
}
```

## Choose authentication

Configure credentials on the client builder. Reserve `WithHeader` and the `Headers` section for ordinary headers. Keep credential values out of source control and logs.

| Method | Fluent registration | Settings under `HttpClients:shipping` |
| --- | --- | --- |
| API key | `WithApiKey(value)`, `WithApiKeyFromConfiguration(configuration, path)`, or `WithApiKeyFromSecret("shipping-key")` | `ApiKey:Value` or `ApiKey:Secret`. Choose the [header or query parameter](#send-an-api-key-in-a-header-or-query-parameter) with `ApiKey:Location`. |
| Basic | `WithBasicAuthentication(user, password)`, `WithBasicAuthenticationFromConfiguration(user, configuration, path)`, or `WithBasicAuthenticationFromSecret(user, "shipping-basic")` | `Basic:UserName` and either `Basic:Password` or `Basic:PasswordSecret` |
| Bearer | `WithAccessToken("shipping-token")` | `AccessToken` |
| Mutual TLS | `WithClientCertificate("shipping-client")` | `ClientCertificate` |

Choose either Basic or bearer authentication. Both use the `Authorization` header. Selecting one in code overrides the other in configuration. A failed bearer lookup blocks the request. You can combine either method with an API key and a client certificate.

For `WithApiKeyFromSecret` or `WithBasicAuthenticationFromSecret`, [register a provider](./common-secrets.md#basic-usage) with `BridgingIT.DevKit.Common.Secrets`. The client reads the credential once per request and reuses it on retries. The Secrets cache policy still applies. Passing a value to `WithApiKey` or `WithBasicAuthentication` captures the value at registration.

By default, a client omits the bearer header only for an [explicitly disabled registration](./common-utilities-access-tokens.md#configure-a-purpose-for-each-environment). Its other credentials still apply. A misspelled name, an invalid registration, or a failed acquisition without a usable token blocks the request.

### Send an API key in a header or query parameter

Prefer the default `X-Api-Key` header. Use `ApiKeyLocation.Query` when a partner requires a query parameter. All three key sources accept the same location and optional name.

| Where the key goes | Fluent registration | Settings under `HttpClients:shipping:ApiKey` |
| --- | --- | --- |
| `X-Api-Key` header | `WithApiKeyFromSecret("shipping-key")` | Omit `Location` or set it to `Header` |
| `X-Partner-Key` header | `WithApiKeyFromSecret("shipping-key", "X-Partner-Key")` | Set `HeaderName` to `X-Partner-Key` |
| `apikey` query parameter | `WithApiKeyFromSecret("shipping-key", ApiKeyLocation.Query)` | Set `Location` to `Query` |
| `access_key` query parameter | `WithApiKeyFromSecret("shipping-key", ApiKeyLocation.Query, "access_key")` | Set `QueryParameterName` to `access_key` |

For example, the following registration sends the existing `region` parameter and one URL-encoded `access_key` on each attempt.

```csharp
services.AddHttpClient("shipping")
    .Configure(c => c
        .WithBaseAddress("https://shipping.example.com/")
        .WithApiKeyFromSecret("shipping-key", ApiKeyLocation.Query, "access_key")
        .RequireHttps()
        .RequireAuthentication());

// In a consumer with an injected IHttpClientFactory
using var client = factory.CreateClient("shipping");
using var response = await client.GetAsync("rates?region=north", cancellationToken);
```

For the same setup with `services.AddHttpClient("shipping").Configure(configuration)`, use the following settings.

```json
{
  "HttpClients": {
    "shipping": {
      "BaseAddress": "https://shipping.example.com/",
      "RequireHttps": true,
      "RequireAuthentication": true,
      "ApiKey": {
        "Secret": "shipping-key",
        "Location": "Query",
        "QueryParameterName": "access_key"
      }
    }
  }
}
```

Choose one name. A configured `QueryParameterName` implies `Query`. A conflicting location or an existing parameter with the same name blocks the request. Use letters A–Z or a–z, digits, `-`, `_`, `.` or `~` for the query name. Supply the original key value and let the client encode it.

DevKit restores the original URI after each attempt. The transport, proxies and destination still receive a URL containing the key. Redact query strings in their logs and traces.

## Control destinations and server trust

The client approves the scheme, host, and effective port of the final URI against the base address or an additional trusted origin. For example, `WithTrustedOrigin("https://rates.example.com:8443")` permits that origin. Omit the path, query, and fragment. An HTTPS base address prevents a downgrade to HTTP.

After a change to the base address, create a new client. Existing clients keep their original destination. Setting `client.BaseAddress` later cannot authorize a different origin. Add any permitted origin explicitly with `WithTrustedOrigin`.

The factory disables redirects and cookies on `SocketsHttpHandler` and `HttpClientHandler`. If you supply a custom primary handler, that handler controls redirects, cookies, client certificates, and server trust.

System trust applies by default. Call `WithTrustedCertificateAuthority("shipping-ca")` for each permitted private root or set `TrustedCertificateAuthorities`. The selected roots replace system roots for this client, including its health checks. Configure [issuer trust](./common-utilities-access-tokens.md#separate-issuer-trust-from-api-trust) independently.

The same defaults apply locally and on hosted systems. Anonymous requests and HTTP endpoints work for development. An explicit `IgnoreServerCertificateValidation()` bypass logs a warning. Mutual TLS always requires HTTPS and a usable client certificate.

Configure each named or typed client independently. For example, `client.WithAccessToken("shipping-token").RequireAuthentication().RequireHttps()` requires a bearer token over verified HTTPS.

- `RequireAuthentication()` rejects anonymous requests, disabled token references, and blank API keys or Basic passwords. It also blocks an anonymous health check.
- `RequireHttps()` rejects HTTP destinations and server validation bypasses for the API and its OAuth issuer. A public HTTPS endpoint can use this setting without credentials.

Set `RequireAuthentication` and `RequireHttps` under `HttpClients:shipping` to configure the same requirements. Explicit fluent values win, including `false`.

## Connect the shipping client to a signing certificate

This example replaces the standalone registrations. The shipping API accepts a bearer token. Its issuer requires a signed client assertion. The host loads the signing certificate and its password from an encrypted EF Core Secrets store.

The first request needs a token. Later requests can reuse it without loading the certificate or contacting the issuer.

```mermaid
sequenceDiagram
	participant Client as HTTP client
	participant Tokens as Access Tokens
	participant Certs as Certificates
	participant Issuer as OAuth issuer
	participant API as Shipping API
	Client->>Client: Approve the API origin
	Client->>Tokens: Get shipping-token
	opt Acquisition or renewal needed
		Tokens->>Certs: Lease shipping-client
		Note over Certs: Load PFX and password<br/>from Secrets if needed
		Certs-->>Tokens: Certificate lease
		Tokens->>Issuer: Signed client assertion
		Issuer-->>Tokens: Bearer token
	end
	Tokens-->>Client: Usable token
	Client->>API: GET /rates with bearer token
	API-->>Client: Shipping rates
```

1. Reference `BridgingIT.DevKit.Infrastructure.EntityFramework`. Implement [`ISecretsContext` and its three sets](./common-secrets.md#prepare-sql-server-or-azure-sql) on `AppDbContext`. Register the context and migrator before Secrets and apply the migration.
2. Supply the connection string and [encryption settings](./common-secrets.md#managed-storage-encryption) before the database starts. Keep the [`HttpClients:shipping` settings](#configure-named-and-typed-clients).
3. For development, supply two `Secrets:Seeds` entries through protected configuration. Set `Key` to `shipping-pfx`, `ContentType` to `application/x-pkcs12`, and `Value` to the Base64 PFX with its private key. Set the second `Key` to `shipping-password` and supply a text `Value`.
4. Register the corresponding public key for `shipping-service` at the issuer. Grant `shipping.read` and replace the example issuer URL.

```csharp
var services = builder.Services;
var configuration = builder.Configuration;
var issuer = "https://identity.example.com";

services.AddSecrets(secrets => secrets
	.WithEntityFramework<AppDbContext>(configuration, ef => ef
		.WithEncryption(true)
		.WithSeeds()));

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
	.Configure(configuration, client => client
		.WithAccessToken("shipping-token")
		.WithMetrics()
		.WithResilience());
```

The last registration preserves the configured base address and `/health` endpoint. After initialization, use `factory.CreateClient("shipping")` and call `GetAsync("rates")` as in Basic Usage. The issuer receives the signed assertion. The API receives the bearer token. The signing certificate stays with the token provider.

If the issuer accepts a client secret, store a text value under `shipping-secret`, omit the certificate registration and PFX seeds, and replace `WithClientAssertionCertificate("shipping-client")` with `WithClientSecretFromSecrets("shipping-secret")`.

For an existing store with both values in place, omit `WithSeeds()`. The shipping client needs only read access. It can use the PFX and password without importing credentials into application configuration.

If the database or seeds are pending, a required lookup can return `SecretsNotReady`. The client sends no request to the API. Start a new request after initialization. For an issuer that binds the token to mutual TLS, use the [certificate binding setup](./common-utilities-access-tokens.md#bind-a-token-to-a-certificate) instead of a signed assertion.

## Limit retries and authentication replays

`WithResilience()` enables transient retries and a circuit breaker. If the host already supplies a Microsoft HTTP resilience handler, the client uses that handler for eligible requests. The following defaults describe the DevKit policy.

| Setting | Default when enabled |
| --- | --- |
| Eligible requests | Replayable `GET` and `HEAD`. Writes need explicit opt-in and idempotency. |
| Transient failures | Network errors, attempt timeouts, HTTP `408`, `429`, and `5xx`. |
| Retries | Up to two after the initial attempt. Exponential backoff with jitter uses a 200 ms base delay. |
| `Retry-After` | Use the server's delay if it fits within the remaining time. Otherwise return the response. |
| Timeout | 30 seconds total by default, including authentication and delays. Each attempt has up to 10 seconds within that deadline. |
| Circuit breaker | A 50% failure threshold with at least 10 attempts in 30 seconds. The default break lasts 30 seconds. |
| Concurrency limit | Off. `WithRateLimit(maximumConcurrency)` on the resilience builder rejects excess calls with `Throttled`. |

DevKit never treats `401` or `403` as transient failures. A `401` with `WWW-Authenticate: Bearer error="invalid_token"` can trigger token renewal and one additional attempt within the original timeout.

By default, only bodyless `GET` and `HEAD` requests qualify for this authentication replay. Opting into idempotent write retries also enables it for those writes. Use `WithAuthenticationReplay(false)` to disable replay. Enable `WithAuthenticationReplay(true)` for other requests only if your partner accepts duplicates.

The client returns the original response if renewal fails or replay is disabled. A second rejection ends the request. The client can resend `StringContent`, `ByteArrayContent`, and `JsonContent`. It never replays streaming content.

### Reuse one key for a shipment

Enable write retries only when the API deduplicates requests by key. `WithIdempotency()` adds `Idempotency-Key` to `POST`, `PUT`, `PATCH`, and `DELETE` requests. Supplying the header alone leaves retries off.

```csharp
services.AddHttpClient("shipping")
	.Configure(configuration, client => client
		.WithResilience()
		.WithIdempotency());
```

For a single shipment, opt in on the request. Save `shipmentId` with the business operation so a later submission can use the same key. Here `shipping` is the configured client and the caller supplies `cancellationToken`.

```csharp
using var request = new HttpRequestMessage(HttpMethod.Post, "shipments")
{
	Content = JsonContent.Create(new { shipmentId })
};
request.WithIdempotencyKey(shipmentId.ToString()).WithWriteRetries();

using var response = await shipping.SendAsync(request, cancellationToken);
Console.WriteLine((int)response.StatusCode);
```

The client preserves an existing nonblank header. Otherwise it uses the supplied key or generates one UUID for the call. Each retry and authentication replay reuses the same key. Set `WithIdempotency("Shipment-Key")` for a different header name. To opt in for every eligible write on a client, add `WithWriteRetries()` to its configuration.

## Check an external API

A configured endpoint enables a manual test by default. An omitted or blank endpoint produces **Not configured**. Setting `HealthCheck:Enabled` to `false` produces **Disabled** when an endpoint exists. Neither case sends a request. Ordinary application traffic continues independently.

Use `IExternalApiCheck.TestAsync` for an active test and `GetStatus` to read the latest observation. A successful result means the check ran. Inspect `State` for the outcome.

```csharp
var checks = host.Services.GetRequiredService<IExternalApiCheck>();
var result = await checks.TestAsync("shipping", cancellationToken);
if (result.IsSuccess)
{
	var status = result.Value;
	Console.WriteLine($"{status.State} at {status.TestedAt:O} in {status.Duration}");
}
else
{
	var error = result.Errors.OfType<IntegrationError>().FirstOrDefault();
	Console.Error.WriteLine(error?.Code ?? "Check unavailable");
}
```

The check resolves a relative endpoint against the client's base address. An absolute URL must match an approved origin. The check inherits authentication and server trust. `AllowAnonymous()` skips credentials for this check alone. A client with `RequireAuthentication()` blocks the anonymous check while leaving valid application calls available.

By default, the check sends a bodyless `GET` and accepts any `2xx` response. One five-second deadline covers credential lookup, the request, an eligible authentication replay, and validation. Checks skip ordinary retries and the application circuit breaker. Use `WithExpectedStatusCodes(...)` to replace the accepted set. A `WithValidator(...)` callback returns `Task<Result>` and runs only after an accepted status.

`ExternalApiStatus.FailureReason` distinguishes a timeout, network failure, credential failure, remote rejection, unexpected status, and failed validation. A secret that blocks dispatch updates `BlockedReason` and leaves the previous endpoint observation and timestamp intact.

### Schedule checks and report readiness

Add an interval to schedule checks. This example accepts only HTTP 200 and flags a successful check that takes longer than one second.

```csharp
services.AddHttpClient("shipping")
	.Configure(configuration, client => client
		.WithHealthCheck("/health", check => check
			.WithExpectedStatusCodes(200)
			.WithLatencyWarning(TimeSpan.FromSeconds(1))
			.WithInterval(TimeSpan.FromMinutes(1))
			.WithReadiness("Required")));
```

An unexpected response, failed validation, network failure, or timeout produces **Unhealthy**. A slow success produces **Degraded**. If a secret lookup blocks dispatch, `TestAsync` returns a failure. Read `BlockedReason` on the snapshot. The previous observation and its `TestedAt` time remain intact.

The `HttpClients` health check has the `ready` and `httpclients` tags. Reading it makes no network call. Only enabled, scheduled checks can affect readiness.

| Readiness policy | Before the first result or after a slow success | Fresh success | Failed check |
| --- | --- | --- | --- |
| `DiagnosticsOnly` (default) | No contribution | No contribution | No contribution |
| `Optional` | Degraded | Healthy | Degraded |
| `Required` | Degraded | Healthy | Unhealthy |

A result becomes stale after two intervals by default. Override the limit with `WithFreshness(...)`. A stale observation contributes **Degraded** for a participating check unless a required check was already **Unhealthy**. Read `State`, `IsStale`, and `ReadinessContribution` separately.

## Simulate failures with chaos rules

Chaos is off by default. Enable it per client in a controlled test host. The following rule returns a simulated `503` on the first two matching attempts.

```csharp
services.AddHttpClient("shipping")
	.Configure(configuration, client => client
		.WithResilience()
		.WithChaos(chaos => chaos
			.Enabled(true)
			.InjectStatusCode(HttpStatusCode.ServiceUnavailable,
				trigger => trigger.First(2).ForMethod(HttpMethod.Get).ForPath("/rates"))));
```

With the default retry policy and a successful third attempt, the partner receives one `GET /rates`. Diagnostics show one successful request, three attempts, two retries, one recovery, two simulations, and zero partner failures.

Use one trigger per rule. Choose `First(n)`, `Every(n)`, `Always()`, or `Probability(p)` with a probability from 0 to 1. Filter by method and path to keep other calls unaffected. Only the first matching rule supplies the outcome. Use `WithSeed(seed)` to repeat the same random choices in a test.

`InjectLatency` delays a real attempt. `InjectStatusCode`, `InjectRateLimit`, `InjectNetworkFailure`, `InjectTimeout`, `InjectAuthenticationFailure`, and `InjectResponse` replace the attempt. A simulated bearer rejection can trigger a real token acquisition for the affected request without retiring the shared token.

Rules apply to application attempts, including retries and authentication replays. Manual and scheduled health checks, OAuth discovery, token acquisition and renewal, secret retrieval, and [Broadcasting](./features-broadcasting.md) bypass chaos and leave its counters unchanged.

For a custom credential source using a participating client, mark each request with its purpose. Pass `RequestPurpose.Secret`, `RequestPurpose.Discovery`, or `RequestPurpose.Token` to `request.ForIntegration(...)`.

Use `WithChaos(chaos => chaos.Enabled(false))` to override `HttpClients:shipping:Chaos:Enabled` without removing the configured rules. The host environment name does not turn simulations off.

## Diagnostics

Inject `IHttpClientStatusProvider` and call `GetStatus("shipping")` or `GetStatus()`. Check the returned result before reading its value. Neither call contacts the API or resolves credentials.

When .NET factory callbacks supply the base address or timeout, the dashboard shows the most recently created client's settings. It omits the path, query, and fragment. Each client still uses its own settings for requests.

| Observation | What to check |
| --- | --- |
| `ConfigurationError` | Look for conflicting credentials, an incompatible token policy, or an invalid origin. The host logs the client name and other clients remain available. |
| Zero attempts | Check `OutboundRequestException.Code` for `DestinationDenied`, `SecretsNotReady`, `SecretUnavailable`, `CredentialFailure`, or `CircularDependency`. A blocked request cannot establish a partner outage. |
| Several attempts | Compare `Retries` with `AuthenticationReplays` and inspect `Simulations`. The final status belongs to the logical request. |
| A healthy endpoint and failed API calls | Compare `IExternalApiCheck.GetStatus` with client traffic. A health endpoint can succeed while the shipment operation fails. |
| `CircuitOpen` or `Throttled` | Inspect `Traffic.CircuitState` and `Traffic.Throttled` before increasing retry limits. |

`History` shows the last 50 requests. Use `WithHistoryLimit(0)` to disable it. `Traffic` covers the last 15 minutes by default. Set `WithTrafficWindow(...)` to change this period. If `PartialCoverage` is true, the figures cover only part of the window.

Use `WithMetrics()` with [Metrics](./features-metrics.md#outbound-http) for request and attempt durations, failures, retries, recoveries, and simulations. Match structured logs by client name and correlation ID. In a web host, append `WithDashboard()` to the client builder for the [Integrations page](./features-presentation-dashboard.md#integrations).
