<img class="bdk-doc-icon" src="assets/features/certificates.svg" width="32" height="32" alt="" align="right">

# Certificates

> Register X.509 certificates by name and rotate them while requests are in progress.

[TOC]

## Overview

Register a certificate by name, then use that name wherever your application needs it. For example, an HTTP client can use `shipping-client` for mutual TLS whether the certificate comes from a file, an operating system store, or a vault.

Install `BridgingIT.DevKit.Common.Utilities`. You can [get a certificate in your code](#get-a-certificate-in-your-code), [choose a source](#sources-and-passwords), or [configure mutual TLS](#partner-trust-and-client-identity) without setting up a dashboard.

## Challenges

During renewal, two certificates can match the same subject. A replacement file might also arrive before its password. Your application needs to select a valid certificate and keep existing requests running.

## Solution

Register each name and its requirements with `AddCertificates`. DevKit validates replacements before using them. By default, a failed reload leaves the previous certificate available while it remains valid. Check [diagnostics](#troubleshooting) to distinguish a failed renewal from an outage.

## Key Features

- Select a store renewal by validity date or require a unique match.
- Require a private key, a specific use, or a trusted chain for a name.
- Load on startup, after startup, or on first use.
- Rotate certificate material and passwords independently.
- Track expiration, failed replacements, and outstanding leases on each host.

## Architecture

Register names at startup. Names are case-insensitive. If you use an HTTP client or another DevKit integration, pass the name directly to its builder. For your own code, inject the service that fits the task.

| Task | Service and method |
| --- | --- |
| Use a certificate in your own operation | `ICertificateProvider.GetAsync(name)` returns a `Result<CertificateLease>`. Keep the lease until the operation finishes. |
| Check availability and expiry | `ICertificateStatusProvider.GetStatus(name)` or `GetAll()` reads the last known status. |
| Apply a replacement on this host | Call `ICertificateOperations.ReloadAsync(name)` or `RetryAsync(name)` after a failure. |

## Use Cases

Use a named certificate when a shipping partner requires mutual TLS, an issuer requires a signed client assertion, or a server needs to renew its HTTPS certificate. Register a partner's public root separately to restrict server trust for one client.

Use [Secrets](./common-secrets.md) directly for an API key or password. For an OAuth client assertion, see the [shipping example](./common-utilities-http-clients.md#connect-the-shipping-client-to-a-signing-certificate). Signing locally requires access to the private key.

## Basic Usage

Create a disposable test certificate in a console host with `BridgingIT.DevKit.Common.Utilities` and `Microsoft.Extensions.Hosting`. This example needs no files, vault, or trusted development root.

```csharp
using var key = RSA.Create(2048);
var request = new CertificateRequest(
	"CN=shipping-client", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var now = DateTimeOffset.UtcNow;
using var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddDays(60));

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddCertificates(certificates => certificates
	.WithHealthChecks()
	.Add("shipping-client", entry => entry
		.FromCertificate(certificate)
		.ForClientAuthentication()));

using var host = builder.Build();
await host.StartAsync();

var provider = host.Services.GetRequiredService<ICertificateProvider>();
var result = await provider.GetAsync("shipping-client");
if (result.IsSuccess)
{
	using var lease = result.Value;
	Console.WriteLine($"{lease.Name} generation {lease.Generation}, expires {lease.ExpiresAt:u}");
}
else
{
	Console.Error.WriteLine("The shipping client certificate is unavailable.");
}

await host.StopAsync();
```

The first successful load prints `shipping-client generation 1` and the UTC expiration. The host borrows `certificate`. The example disposes the lease first and the supplied certificate after the host.

## Get a certificate in your code

If a partner SDK takes an `X509Certificate2`, inject `ICertificateProvider` as `certificateProvider`. Call `GetAsync` with the registered name to get a `Result<CertificateLease>`.

In this example, the worker method and your SDK adapter's `SyncShipmentsAsync` both return `Task<Result>`. If lookup fails, `Unwrap()` returns the errors to the caller. The `await` keeps the lease alive until the SDK call finishes.

```csharp
var result = await certificateProvider.GetAsync("shipping-client", cancellationToken);
if (!result.IsSuccess)
{
	return result.Unwrap();
}

using var lease = result.Value;
var certificate = lease.Certificate;
var thumbprint = lease.Thumbprint;
var expiresAt = lease.ExpiresAt;
var hasPrivateKey = lease.HasPrivateKey;

return await shippingSdk.SyncShipmentsAsync(certificate, cancellationToken);
```

Use `GetRequiredAsync` if you want a lookup failure to throw a `ResultException`.

```csharp
using var lease = await certificateProvider.GetRequiredAsync(
	"shipping-client", cancellationToken);

return await shippingSdk.SyncShipmentsAsync(lease.Certificate, cancellationToken);
```

Dispose the lease only. If the SDK retains the certificate after the call, keep the lease for as long as the SDK uses it. If [rotation](#rotation-and-recovery) succeeds during the call, the current lease keeps the original certificate alive. The next lookup gets the replacement.

## Sources and passwords

Select one source per name. The following methods belong to `CertificateBuilder`.

| Source | Input and behavior |
| --- | --- |
| `FromFile(path)` | PFX or P12, a single DER certificate such as a CER or CRT file, or PEM content. |
| `FromPemFile(path, privateKeyPath)` | PEM certificate and optional separate key file. The certificate file can also contain the key. |
| `FromStore(subject)` | Subject search in `StoreName.My` under `StoreLocation.CurrentUser` by default. |
| `FromConfiguration(key)` | Base64 certificate data or PEM text at the referenced configuration key. |
| `FromSecret(name)` | Binary PFX, P12, or DER data, or PEM text, from the host's [Secrets provider](./common-secrets.md#provider-selection). |
| `FromCertificate(certificate)` | A fixed `X509Certificate2` instance. Replacing the instance requires a restart. |
| `FromFactory(loader)` | An asynchronous delegate that receives `IServiceProvider` and a cancellation token and returns `Task<Result<X509Certificate2>>`. |
| `FromProvider<TProvider>()` | A concrete `ICertificateSource` registered in dependency injection. `LoadAsync` receives the logical name and cancellation token. |
| `FromAzureKeyVault(vaultUri, certificateName)` | Direct certificate access through `Infrastructure.Azure`. An optional `version` pins one vault version. |

### Supply a source through configuration

To select a file per environment, pass the host configuration to `AddCertificates`. Keep the client authentication requirement in code and put the file path and password reference under `Certificates:Registrations`.

```csharp
services.AddCertificates(configuration, certificates => certificates
	.Add("shipping-client", entry => entry.ForClientAuthentication()));
```

```json
{
	"Certificates": {
		"Registrations": {
			"shipping-client": {
				"Source": "File",
				"Path": "/run/shipping/client.pfx",
				"PasswordKey": "Shipping:CertificatePassword",
				"LoadingMode": "OnDemand"
			}
		}
	}
}
```

Supply `Shipping:CertificatePassword` through a protected configuration source. A fluent source overrides a configured source. Two different fluent sources for the same name produce `CertificateSourceConflict` before either source runs. Restart the host to change paths, selectors, key names, policies, or intervals. Reloads use the current contents at the original locations.

Imports are passwordless by default. `WithPasswordFromConfiguration(key)` and `WithPasswordFromSecret(name)` resolve the password on every load. `WithPassword` accepts a value in code or an asynchronous resolver returning `Task<Result<string>>`. `WithoutPassword()` clears a password reference. Configuration accepts `PasswordKey` or `PasswordSecretName` and rejects inline `Password`.

### Read a PFX and password from Secrets

Register a provider with `AddSecrets` from `BridgingIT.DevKit.Common.Secrets`. Supply `shipping-pfx` as binary data with content type `application/x-pkcs12`. Supply `shipping-password` as text. Use this registration in place of the file source.

```csharp
services.AddCertificates(certificates => certificates
	.Add("shipping-client", entry => entry
		.FromSecret("shipping-pfx")
		.WithPasswordFromSecret("shipping-password")
		.ForClientAuthentication()));
```

When you rotate a PFX, update both secrets before requesting a reload. The reload reads both values again. Expiring a Secrets cache entry alone leaves the active certificate unchanged. A missing password fails the load.

### Read a certificate directly from Azure Key Vault

`FromAzureKeyVault` uses a system-assigned managed identity by default. The identity callback accepts `WithManagedIdentity(clientId)` or `WithWorkloadIdentity()`. An overload accepts a host-supplied `TokenCredential`. This source works independently of the Azure Secrets provider and Access Tokens.

Use `requirePrivateKey: false` for a public certificate such as a partner root. For client authentication, require an exportable private key and grant the identity access to download the certificate. A public certificate alone cannot sign or authenticate a client.

For configuration-based vault registrations, call `services.AddCertificates(configuration).WithAzureKeyVault(configuration)`. Set `Source` to `AzureKeyVault` and supply `VaultUri`, `CertificateName`, and an optional `Version` under the registration.

## Store selection and validation

`FromStore(subject)` matches part of the certificate's simple name without regard to case. For a distinguished name or a pinned thumbprint, use `FromStore(storeName, location, findType, value)` with `X509FindType.FindBySubjectDistinguishedName` or `X509FindType.FindByThumbprint`.

During renewal, `PreferNewestValid()` selects the eligible certificate with the latest start date (`NotBefore`). This is the default. A future certificate waits until its start date. Ties return `CertificateAmbiguous`. Use `RequireUnique()` to reject any overlap.

`ForClientAuthentication()`, `ForServerAuthentication()`, and `ForSigning()` require a private key. DevKit checks validity dates and any key usage restrictions. A root certificate also needs the CA basic constraint.

`RequirePrivateKey`, `RequireSubject`, `RequireIssuer`, `RequireThumbprint`, `RequireKeyUsage`, `RequireExtendedKeyUsage`, and `Validate` add checks. Chain validation is opt-in. `RequireTrustedChain()` leaves revocation checking off by default. `WithRevocationCheck()` enables chain validation with online revocation checks by default.

## Startup and lease ownership

| Loading mode | First attempt |
| --- | --- |
| `OnStartup()`, the default | The host waits for the initial attempt or its timeout. Retries run later. |
| `InBackground()` | The worker starts the check after host startup. An earlier acquisition can start it first. |
| `OnDemand()` | The first acquisition or an explicit `LoadAsync` starts the check. Reading status leaves the source untouched. |

An EF-backed source or password can return `SecretsNotReady`. The provider defers the load and schedules another attempt when [EF initialization](./common-secrets.md#ef-core-startup) finishes. An unused `OnDemand` registration stays idle.

A mandatory Kestrel HTTPS binding needs a usable certificate before the listener starts, even for `OnDemand` or `Optional` registrations. Use a source and password independent of deferred initialization for that binding.

When you [get a certificate in your code](#get-a-certificate-in-your-code), never dispose `lease.Certificate` yourself or reuse it after disposing the lease. Cancelling your wait raises `OperationCanceledException`.

If you pass an existing instance with `FromCertificate`, keep it alive until the host finishes using it. DevKit manages certificates from the other sources by default. If a custom loader returns an instance your application owns, use `WithOwnership(CertificateOwnership.Borrowed)`. To give DevKit responsibility for an in-memory instance, select `CertificateOwnership.Owned`.

## Partner trust and client identity

The API validates the client certificate for mutual TLS. The shipping client separately validates the server. This example uses the previously registered `shipping-client` and trusts two public roots during a partner's CA renewal.

```csharp
services.AddCertificates(certificates => certificates
	.Add("shipping-ca", entry => entry.FromFile("/run/shipping/current.cer"))
	.Add("shipping-next-ca", entry => entry.FromFile("/run/shipping/next.cer")));

services.AddHttpClient("shipping")
	.Configure(client => client
		.WithBaseAddress("https://shipping.example/")
		.WithClientCertificate("shipping-client")
		.WithTrustedCertificateAuthority("shipping-ca")
		.WithTrustedCertificateAuthority("shipping-next-ca"));
```

System trust applies by default. Named roots restrict trust to that client's configured authorities. The transport still checks the hostname, validity, chain, and server usage. Configure the [token issuer's trust](./common-utilities-access-tokens.md#separate-issuer-trust-from-api-trust) independently. A trusted root alone grants no permission to send credentials to a different origin.

Server validation defaults to enabled. `IgnoreServerCertificateValidation()` explicitly accepts any server certificate for that client, including a hostname mismatch. Restrict this option to disposable test credentials. `IgnoreServerCertificateValidation(false)` restores validation.

Call `RequireHttps()` on the HTTP client or OAuth builder to reject the bypass for that registration. Mutual TLS always requires HTTPS and a usable client certificate.

## Rotation and recovery

DevKit watches files and configuration for changes. A local Secrets write also triggers a check. Polling picks up external changes and missed file events. After deploying a replacement, verify the expiry and thumbprint on each host.

Existing leases keep their certificate until the caller disposes them. The outcome of a reload determines which certificate the next caller receives.

```mermaid
flowchart TD
	Reload["Reload a named certificate"] --> Outcome{"Load and validation result"}
	Outcome -->|Valid replacement| New["Issue new leases from<br/>the next generation"]
	Outcome -->|Unchanged| Keep["Keep the current generation"]
	Outcome -->|Failed| Fallback{"Previous certificate still valid<br/>and fallback allowed?"}
	Fallback -->|Yes| Keep
	Fallback -->|No| Block["Block new leases"]
```

By default, callers can keep using the previous valid certificate after a failed reload. Use `FailOnReloadError()` to block new acquisitions until a check succeeds.

| Setting | Default |
| --- | --- |
| Load or reload timeout, including validation | 30 seconds |
| Retry delay | 5 seconds initially, then exponential backoff with jitter up to 5 minutes |
| File change debounce | 1 second |
| Poll interval for files, store entries, unpinned vault certificates, and Secrets references | 15 minutes |
| Expiration check | Hourly |
| In-memory history | The last 64 completed reload attempts per name |

Set `WithLoadTimeout`, `WithRetryDelay`, and `WithFileDebounce` on `CertificatesBuilder` to change the defaults. A successful check resets the retry delay. Use `ReloadOnChange` with a change token or `ReloadEvery` on an individual registration. `DisableAutoReload()` leaves explicit operations and date checks available. A pinned vault version stays pinned on reload.

Use `ICertificateOperations` to recover after correcting the source. `ValidateAsync` checks the current certificate without fetching another. `ReloadAsync` rereads a source that has already run. `RetryAsync` bypasses the delay after failure. `ReloadAllAsync` returns individual statuses, including skipped fixed instances and unused on-demand registrations. Inspect each outcome even when the batch succeeds.

### When consumers adopt a replacement

| Consumer | When the replacement takes effect |
| --- | --- |
| [HTTP Clients](./common-utilities-http-clients.md) | New requests use the current client certificate and trusted roots. In-flight requests can finish with the old certificate. |
| [Access Tokens](./common-utilities-access-tokens.md) | `WithClientAssertionCertificate("shipping-client")` signs the next assertion for `shipping-token`. `WithClientCertificate` selects issuer mutual TLS. New discovery and token requests use the current issuer roots. |
| [Certificate-bound tokens](./common-utilities-access-tokens.md#bind-a-token-to-a-certificate) | After rotation the HTTP client needs a new token bound to the replacement certificate. |
| Kestrel in `Presentation.Web` | New TLS connections use the replacement. An unavailable certificate prevents the HTTPS listener from starting. |
| JWT in `Presentation.Web` | `WithSigningCertificate(name)` resolves verification keys for the authentication scheme. `JwtCertificateSigner.SignAsync` needs the current private key. |
| [EF Core Secrets](./common-secrets.md#renew-or-replace-a-wrapping-certificate) | A renewed certificate with the same RSA key pair opens the existing wrapper. For a new key pair, stage the old key under a historical name, switch hosts, and call `RewrapEncryptionKeyAsync()` once. |
| [In-memory Secrets](./common-secrets.md#test-encryption-without-a-database) | Test the same renewal and rewrap steps within a single host. Rebuilding the host discards the wrapped key. |
| ASP.NET Core Data Protection | `ProtectKeysWithNamedCertificate(name, historicalNames)` uses the current certificate for newly protected keys. Keep the previous RSA private keys under separate names for existing keys. |
| [SMTP](./features-notifications.md#migrate-to-managed-smtp-credentials) | `WithClientCertificate(name)` on the email builder selects the certificate for the next connection. An active send retains its lease. |
| [Broadcasting](./features-broadcasting.md#migrate-sender-and-receiver-authentication) | The named `HttpBroadcastTransport.ClientName` client uses the current credentials for new sends. `RequireClientCertificate(validate)` on the receiver checks the peer independently. |

### Configure ASP.NET Core adapters

Reference `BridgingIT.DevKit.Presentation.Web` and register the five certificate names below with `AddCertificates`. The host supplies `Authentication:Authority` and its issuer and audience settings. `cutoffUtc` is the original `DateTimeOffset` deadline for accepting the previous issuer key.

```csharp
builder.WebHost.UseNamedServerCertificate("listener", 443);

services.AddJwtBearerAuthentication(configuration)
	.WithSigningCertificate("issuer")
	.WithPreviousSigningKeys(TimeSpan.FromMinutes(30))
	.WithPreviousSigningKeys("previous", cutoffUtc);

services.AddDataProtection()
	.ProtectKeysWithNamedCertificate("current", "archive");
```

JWT verification uses the active key by default. The token's `kid` must match a permitted certificate thumbprint. On a host that issues tokens, `JwtCertificateSigner.SignAsync(descriptor, cancellationToken)` takes a `SecurityTokenDescriptor` and returns a `Result<string>`. Signing requires the active private key. Verification can use a public certificate.

For direct validation, pass the scheme's `TokenValidationParameters` to `JsonWebTokenHandler.ValidateTokenAsync`. If you select `FailOnReloadError()`, a failed reload also blocks verification with the affected key.

The duration overload keeps previously observed public keys in memory. Choose a window that covers token lifetime and clock skew. The named overload allows verification across restarts. Preserve the original UTC cutoff. A key stops working at its cutoff, certificate expiration, or local revocation through `signer.Revoke(kid)`, whichever comes first.

For [SQL protection](./common-secrets.md#protect-the-sql-master-key-with-a-certificate), keep the RSA certificate and its password outside the store they unlock. Keep the old private keys for backups. Reloading a certificate alone never changes the SQL master key.

For Data Protection, retain the previous private keys under separate names. `ForHistoricalDecryption()` allows an expired certificate to decrypt existing keys and prevents normal use through `GetAsync`.

## Readiness and diagnostics

`WithHealthChecks()` adds one `Certificates` check tagged `ready` and `certificates`. The check reads snapshots and reports the worst contributing state. `Required()` and `Optional()` affect readiness. Both reject dependent operations when no usable certificate exists.

| Condition | Readiness contribution |
| --- | --- |
| Unused `OnDemand`, deferred initial load, or a Secrets lookup failure alone | No contribution |
| First check pending or in progress | `Degraded` |
| Valid with more than 30 days left | `Healthy` |
| `ExpiringSoon`, more than 7 and at most 30 days left | `Healthy` with a warning |
| `Critical`, more than zero and at most 7 days left | `Degraded` |
| Failed reload while a previous certificate remains usable | `Degraded`, except for a Secrets lookup failure alone |
| Missing, expired, or invalid with no usable certificate | `Unhealthy` for `Required()`, the default. `Degraded` for `Optional()`. |

Change the warning and critical windows globally or per name with `WarnBeforeExpiration` and `CriticalBeforeExpiration`. Independent certificate failures still count when a secret is unavailable. The [Secrets readiness check](./common-secrets.md#readiness-and-diagnostics) reports provider availability.

`WithMetrics()` enables [certificate metrics](./features-metrics.md#certificates) when the host supplies `IMetricsService`. In `Presentation.Web`, `WithDashboard()` adds the **Certificates** tab to [Integrations](./features-presentation-dashboard.md#integrations). Operations require `AllowOperations()` and `WithOperationsPolicy(policy)` on the dashboard options. Each action affects the receiving host.

## Troubleshooting

Start with `ICertificateStatusProvider.GetStatus("shipping-client")`. A successful result means the provider recognizes the name. Check `IsAvailable` and `Validity` on the returned status, then compare them with `LastOutcome`, `ErrorCode`, and `ValidationFailures`. `LastFailure` can refer to an earlier incident after recovery.

| Observation | Check |
| --- | --- |
| `UnknownCertificate` or `CertificateSourceMissing` | Check the logical name and the deployment's source registration. Storing `shipping-pfx` alone does not register `shipping-client`. |
| `CertificateMissing` or `CertificateAmbiguous` | Check the path, store location, and eligible matches. Pin a thumbprint if the deployment must select one exact certificate. |
| `SecretsNotReady` or `SecretUnavailable` | Check the context readiness signal, seed completion, and both secret references. |
| `PasswordMissing`, `IncorrectPassword`, or `CertificateLoadFailed` | Verify the password reference, file format, and matching private key. A malformed encrypted PEM can produce the same import error as a wrong password. |
| `CertificateValidationFailed` | Inspect the failed checks, validity dates, usage restrictions, and private key availability. |
| `CertificateTimeout` or `CircularDependency` | Check source latency or remove a lookup that depends on its own certificate. A cycle needs a configuration fix. |
