<img class="bdk-doc-icon" src="assets/features/access-tokens.svg" width="32" height="32" alt="" align="right">

# Access Tokens

> Give a backend application a named identity for outbound calls and share its access token across callers in one host.

[TOC]

## Overview

Use Access Tokens when your application needs a token to call another service. Register a name such as `shipping-token` for each audience and set of permissions. A [named HTTP client](./common-utilities-http-clients.md#choose-authentication) can attach the bearer token for you. A worker can [request it directly](#get-a-token-in-your-code).

Install `BridgingIT.DevKit.Common.Utilities` on the server. For signed-in users, see [Presentation Authentication](./features-presentation-authentication.md).

## Challenges

A shipment worker can make hundreds of API calls with one token. Requesting a token for each call puts unnecessary load on the issuer. Keeping it too long leads to rejected requests.

## Solution

Call `GetAsync("shipping-token")` whenever you need a token. DevKit reuses valid tokens and handles [renewal](#renewal-and-invalidation). If renewal fails, check [diagnostics](#diagnostics-and-readiness) to see whether calls can continue.

## Key Features

- OAuth2 client credentials with a client secret, signed assertion, or mutual TLS.
- Fixed tokens, asynchronous factories, custom providers, and optional Azure identities.
- On-demand acquisition, optional background renewal, forced renewal, and invalidation by name.
- Separate server trust settings for the issuer and the external API.
- Passive status and readiness checks with a bounded history of source attempts.

## Architecture

Choose how your application uses the registration.

| Task | API |
| --- | --- |
| Define the issuer, credentials, and scopes at startup | `services.AddAccessTokens(...)` |
| Authenticate outgoing HTTP requests | `client.WithAccessToken("shipping-token")` |
| Acquire or renew a token in your own code | Inject `IAccessTokenProvider` and check the returned [Result](./features-results.md). |
| Check expiration or investigate a failed renewal | Inject `IAccessTokenStatusProvider`. Reading status makes no request to the issuer. |

Names are case-insensitive. Scopes are fixed at registration. Each host caches its own tokens, so two replicas can renew at different times.

## Use Cases

Use a named token for a background job, [SMTP relay](./features-notifications.md#migrate-to-managed-smtp-credentials), or [broadcast peer](./features-broadcasting.md#migrate-sender-and-receiver-authentication). If a partner accepts an API key or Basic authentication directly, [configure the HTTP client](./common-utilities-http-clients.md#choose-authentication) without registering a token.

## Basic Usage

Start with a .NET worker or console host that references `BridgingIT.DevKit.Common.Utilities` and `Microsoft.Extensions.Hosting`. Replace the fictional token endpoint and client ID with values from an issuer that accepts `client_secret_basic`. Supply `Shipping:ClientSecret` through protected host configuration.

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAccessTokens(tokens => tokens
	.Add("shipping-token", token => token
		.WithTokenEndpoint("https://identity.example.com/token")
		.WithClientId("shipping-service")
		.WithClientSecretFromConfiguration("Shipping:ClientSecret")
		.WithScopes("shipping.read")));

using var host = builder.Build();
await host.StartAsync();
var provider = host.Services.GetRequiredService<IAccessTokenProvider>();
var result = await provider.GetAsync("shipping-token");

if (result.IsSuccess)
{
	Console.WriteLine($"{result.Value.Type} expires at {result.Value.ExpiresAt:O}");
}
else
{
	var error = result.Errors.OfType<IntegrationError>().FirstOrDefault();
	Console.Error.WriteLine(error?.Code ?? "Token unavailable");
}

await host.StopAsync();
```

A successful call prints `Bearer` and the UTC expiration. A second call before renewal reuses the token.

To send the token to an API, add this registration before `builder.Build()`. Inject `IHttpClientFactory` and call `CreateClient("shipping")` where you make requests.

```csharp
builder.Services.AddHttpClient("shipping")
    .Configure(client => client
        .WithBaseAddress("https://shipping.example.com/")
        .WithAccessToken("shipping-token")
        .RequireAuthentication()
        .RequireHttps());
```

## Get a token in your code

If a partner SDK takes a token string, inject `IAccessTokenProvider` as `tokenProvider`. You can use the registered name without configuring an HTTP client. Call `GetAsync` for each operation and let the provider handle [caching and renewal](#renewal-and-invalidation).

In this example, the worker method and your SDK adapter's `SyncShipmentsAsync` both return `Task<Result>`. If acquisition fails, `Unwrap()` returns the errors to the caller and the worker skips the SDK call.

```csharp
var result = await tokenProvider.GetAsync("shipping-token", cancellationToken);
if (!result.IsSuccess)
{
	return result.Unwrap();
}

var token = result.Value;
var type = token.Type;
var expiresAt = token.ExpiresAt;
var value = token.Reveal();

return await shippingSdk.SyncShipmentsAsync(value, cancellationToken);
```

Use `GetRequiredAsync` if you want a lookup failure to throw a `ResultException`.

```csharp
var token = await tokenProvider.GetRequiredAsync("shipping-token", cancellationToken);
return await shippingSdk.SyncShipmentsAsync(token.Reveal(), cancellationToken);
```

Keep `AccessToken.Value` and the return value of `Reveal()` out of logs. Both expose the credential. `ToString()` returns `[REDACTED]`. If the issuer [binds the token to a certificate](#bind-a-token-to-a-certificate), the SDK must also present the matching certificate.

## Configure a purpose for each environment

Pass the configuration root to `AddAccessTokens(configuration)` to read `AccessTokens:<name>`. With `AddAccessTokens(configuration, callback)`, explicit fluent assignments override the corresponding settings, including `false`. Conflicting assignments at the same priority can leave the name in **Configuration error**. Other names remain available.

The following configuration uses discovery and a reference to the host's client secret. Use it as an alternative to the registration in Basic Usage.

```json
{
	"AccessTokens": {
		"shipping-token": {
			"Authority": "https://identity.example.com",
			"ClientId": "shipping-service",
			"ClientSecretKey": "Shipping:ClientSecret",
			"Scopes": ["shipping.read"],
			"BackgroundRenewal": true
		}
	}
}
```

For a stub that accepts anonymous requests, disable the token in the host's development settings with `AccessTokens:shipping-token:Enabled=false`. Alternatively, let the host choose the condition in code.

```csharp
builder.Services.AddAccessTokens(builder.Configuration, tokens => tokens
	.Add("shipping-token", token => token
		.Enabled(!builder.Environment.IsDevelopment())));
```

This example disables the token in every Development host, including hosted development. By default, registrations are enabled. A disabled registration skips issuer setup, acquisition, renewal, and readiness.

| Consumer | Effect of an explicitly disabled token |
| --- | --- |
| Direct `GetAsync` | Returns a failure with code `Disabled`. |
| HTTP client with default settings | Omits the bearer header. The API key, client certificate, and destination checks still apply. |
| HTTP client with `RequireAuthentication()` | Blocks the request before dispatch. |
| SMTP with managed OAuth2 | Blocks delivery. |

An unknown name returns `UnknownRegistration`. An invalid definition returns `ConfigurationError`. Neither case permits an anonymous request. A failed acquisition also blocks dispatch when no usable token remains.

## Choose the OAuth endpoint and credential

Select one endpoint and one authentication method per registration. The grant is `client_credentials`. The client sends the configured scopes with each grant request.

| Endpoint selection | Behavior |
| --- | --- |
| `WithTokenEndpoint(url)` | Posts directly to the configured endpoint and skips discovery. |
| `WithAuthority(issuer)` | Reads OpenID Connect discovery metadata on demand. |
| `WithAuthority(issuer).WithOAuthDiscovery()` | Reads OAuth authorization server metadata on demand. |

Discovery sends no client credentials. The returned issuer must match exactly, including its path and trailing slash. If metadata lists supported authentication methods, it must include the selected method. The client never retries with a different method.

| Credential | Authentication at the token endpoint |
| --- | --- |
| `WithClientSecret(value)` | Uses a fixed value with `client_secret_basic`. |
| `WithClientSecretFromConfiguration("Shipping:ClientSecret")` | Reads the referenced setting on acquisition or renewal. |
| `WithClientSecretFromSecrets("shipping-secret")` | Register [Secrets](./common-secrets.md) with `BridgingIT.DevKit.Common.Secrets`. The client reads the key when acquiring or renewing a token. |
| `WithClientAssertionCertificate("shipping-client")` | Uses the private key to sign a short-lived `private_key_jwt` assertion for the token endpoint. |
| `WithClientCertificate("shipping-client")` | Presents a client certificate to the token endpoint over mutual TLS with `tls_client_auth`. |

For a provider that expects the secret in the form body, add `WithClientSecretPost()` to the chosen secret method. The issuer must return a bearer token with a positive `expires_in`, or the registration must supply a positive `WithLifetime(...)` when the issuer omits it.

### Separate issuer trust from API trust

A discovered token endpoint must share the issuer's origin or match a `WithTrustedTokenOrigin("https://tokens.example.com")` entry. The check compares scheme, host, and effective port. OAuth requests do not follow redirects or downgrade HTTPS.

DevKit trusts the system roots by default. For a private issuer, call `WithTrustedCertificateAuthority("identity-ca")` for each root you want to trust. Discovery and token requests then trust only those roots.

Configure the API's origins and roots separately on the [HTTP client](./common-utilities-http-clients.md#control-destinations-and-server-trust). An issuer root does not authorize an API destination. Signing an assertion does not send the certificate to the API.

Local and hosted development can use HTTP. For verified HTTPS, call `RequireHttps()` or set `AccessTokens:shipping-token:RequireHttps` to `true`. This also rejects `IgnoreServerCertificateValidation()`. Mutual TLS always requires HTTPS.

For client secrets, pass `allowEmpty: false` to `WithClientSecret`, `WithClientSecretFromConfiguration`, or `WithClientSecretFromSecrets`. The equivalent setting is `AllowEmptyClientSecret: false`. Every acquisition checks the current value. An absent credential always blocks acquisition.

An HTTP client that requires HTTPS and an SMTP relay that requires authentication both reject an OAuth issuer using HTTP or a validation bypass, even on a cache hit. Other clients keep their own settings.

### Bind a token to a certificate

Use binding only when the issuer issues certificate-bound tokens and the API checks the binding. Register `shipping-client` for client authentication as described in [Certificates](./common-utilities-certificates.md). Use the same name on both connections.

```csharp
services.AddAccessTokens(tokens => tokens
	.Add("shipping-token", token => token
		.WithAuthority("https://identity.example.com")
		.WithClientId("shipping-service")
		.WithClientCertificate("shipping-client")
		.WithCertificateBinding()
		.WithScopes("shipping.read")));

services.AddHttpClient("shipping")
	.Configure(client => client
		.WithBaseAddress("https://shipping.example.com/")
		.WithAccessToken("shipping-token")
		.WithClientCertificate("shipping-client"));
```

After rotating a bound certificate, the HTTP client requests a token that matches the replacement. If you send requests yourself, check `token.TryMatch(lease)` before sending.

Rotating an ordinary client secret or [assertion certificate](./common-utilities-http-clients.md#connect-the-shipping-client-to-a-signing-certificate) leaves an existing bearer token usable. Call `RenewAsync` if you need to test the new credential immediately.

## Use another token source

Choose one source for the name. The provider returns a failure if that source cannot issue a usable token.

| Source | Registration and lifetime |
| --- | --- |
| Fixed token | `FromToken(value, expiresAt)` or `FromConfiguration("Shipping:Token").WithExpiresAt(expiresAt)`. You can also specify `WithIssuedAt(issuedAt).WithLifetime(lifetime)` for a configuration reference. Rereading the value does not restart its lifetime. |
| Factory | `FromFactory(...)` receives the scoped service provider, optionally the fixed scopes, and a cancellation token. Return `Task<Result<AccessToken>>`. |
| Custom source | Register the implementation in dependency injection and select `FromProvider<TProvider>()`. Implement `IAccessTokenSource.AcquireAsync(IReadOnlyList<string>, CancellationToken)`. Supply an expiration or configure a lifetime for newly issued tokens. |

For Azure, reference `BridgingIT.DevKit.Infrastructure.Azure`. This standalone registration requests a fixed scope with the host's system-assigned managed identity.

```csharp
services.AddAccessTokens(tokens => tokens
	.Add("shipping-token", token => token
		.WithManagedIdentity()
		.WithScopes("api://shipping/.default")));
```

Use `WithManagedIdentity(clientId)` for a user-assigned identity, `WithWorkloadIdentity()` for federation, or `WithAzureCredential(credential)` for an application-supplied Azure `TokenCredential`. The adapter also accepts `WithAzureCredential(configuration.GetSection("Shipping:Identity"))`. The section selects `Identity` and an optional `ClientId` or `CredentialName`. Azure Key Vault access for Secrets or Certificates has its own identity configuration.

## Renewal and invalidation

The provider starts renewal on the first request in the final 10% of the token lifetime, capped at five minutes. For a one-hour token, renewal starts five minutes before expiry. `WithBackgroundRenewal()` also renews previously acquired tokens without waiting for another caller. The default source timeout is 30 seconds. Set `WithTimeout(...)` to change it.

Two workers on the same host can request `shipping-token` while renewal is due. If one worker cancels its wait, the other still receives the result of the shared request.

```mermaid
sequenceDiagram
	participant A as Worker A
	participant B as Worker B
	participant Tokens as Access Tokens
	participant Issuer as OAuth issuer
	A->>Tokens: GetAsync for shipping-token
	Tokens->>Issuer: Request a new token
	B->>Tokens: GetAsync for shipping-token
	Note over B,Tokens: Join the pending request
	A--xTokens: Cancel only A's wait
	Issuer-->>Tokens: New token and lifetime
	Tokens->>Tokens: Cache the token and set the next renewal time
	Tokens-->>B: Return the new token
	A->>Tokens: GetAsync again
	Tokens-->>A: Return the cached token
```

| Operation on `IAccessTokenProvider` | When to use it |
| --- | --- |
| `GetAsync(name, cancellationToken)` | Get a usable token for a call. If renewal fails, a valid token can still work until it expires. |
| `RenewAsync(name, cancellationToken)` | Request a fresh token and see whether renewal succeeded. |
| `InvalidateAsync(name, cancellationToken)` | Discard the cached token. The next request acquires one. |
| `RejectAsync(name, rejected, cancellationToken: cancellationToken)` | Report a token that a partner rejected. A newer token stays usable. |

Caller cancellation propagates as `OperationCanceledException` with both [lookup methods](#get-a-token-in-your-code).

A failed renewal normally schedules another attempt with exponential backoff from one second to five minutes. Expiration still ends token use. A circular lookup returns `CircularDependency` and suppresses automatic retries. Check the dependencies of custom factories before forcing a renewal.

The HTTP client recognizes a `401` bearer challenge with `error="invalid_token"`. It allows at most one [authentication replay](./common-utilities-http-clients.md#limit-retries-and-authentication-replays). Other `401` responses and all `403` responses pass through without renewal.

## Diagnostics and readiness

Call `IAccessTokenStatusProvider.GetStatus("shipping-token")` or `GetAll()`. Check the returned result, then start with `IsUsable` and `LastFailure`. A token can still work after renewal fails. Check `RetryAt` against `ExpiresAt` to see how much time remains. Use the `AttemptId` in `History` to find the corresponding log entries.

Call `WithHealthChecks()` on the token collection to register `AccessTokens` with the `ready` and `access_tokens` tags. The check reads local observations only.

| Condition | Required by default | `Optional()` |
| --- | --- | --- |
| Disabled, unused, or expired between uses without a failure | No contribution | No contribution |
| Usable after successful acquisition | Healthy | Healthy |
| Failed renewal with a usable token | Degraded | Degraded |
| Invalid registration or unresolved acquisition failure without a usable token | Unhealthy | Degraded |

A blocked secret lookup reported as `SecretsNotReady` or `SecretUnavailable` records a diagnostic without creating a new issuer failure. Check the [Secrets provider](./common-secrets.md) before troubleshooting the issuer.

Use `WithMetrics()` with [Metrics](./features-metrics.md#access-tokens) to distinguish caller requests from source attempts. In a web host, chain `WithDashboard()` after `AddAccessTokens(...)` to include tokens on the [Integrations page](./features-presentation-dashboard.md#integrations).
