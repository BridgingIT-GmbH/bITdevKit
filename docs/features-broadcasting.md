<img class="bdk-doc-icon" src="assets/features/broadcasting.svg" width="32" height="32" alt="" align="right">

# Broadcasting

> Send a short-lived typed notification to every active application node in one or more scopes.

[TOC]

## Overview

Broadcasting distributes immediate control notifications across the currently registered nodes of an application. Each node registers the scopes that it serves. A publisher selects active nodes in the target scopes and sends the same typed payload to each node.

The feature is best effort. It does not store broadcasts for later delivery, replay missed broadcasts, or provide queue semantics. Use it for events such as cache invalidation, configuration refresh, and local operational probes where stale nodes can recover through their normal read path.

## Challenges

Multi-node applications sometimes need every live process to react to the same small notification. A normal competing-consumer queue sends a message to one consumer, not every node.

Static node lists become stale as processes start, stop, or move. Direct HTTP calls also leave each application to implement discovery, bounded fan-out, timeouts, duplicate protection, payload validation, and receiver authentication.

A reusable module may need to contribute a handler or a scope without taking ownership of the complete host configuration.

## Solution

`AddBroadcasting(...)` creates one shared runtime for the host. Repeated calls reopen the same registration and combine scopes and handlers.

`IBroadcastService.PublishAsync(...)` reads an immutable target snapshot from `IBroadcastRegistryStore`, creates one envelope, and delivers it to each selected node. The local dispatcher gives each payload type a bounded handler queue. The receiver checks the envelope lifetime, payload size, target scope, payload type, and duplicate ID before admission.

The default in-memory registry and local-only transport support one process. Multi-node hosts can select the Entity Framework registry and the HTTP transport.

## Key Features

- Typed payloads and one `IBroadcastHandler<TBroadcast>` per payload type
- Case-insensitive node identities and scopes
- A `default` scope when registration and publication omit scopes
- Re-entrant host configuration across modules
- Bounded concurrent delivery and per-node timeouts
- Per-handler bounded queues
- Payload lifetime and size limits
- Duplicate ID retention on each receiving node
- In-memory and Entity Framework registry providers
- Local-only and HTTP transports
- Named HTTP sender credentials and separate receiver checks for a shared secret, bearer token, client certificate, or custom policy
- Correlation ID propagation
- Metrics, diagnostics, dashboard integration, and console commands

## Architecture

Broadcasting separates discovery, transport, admission, and handler execution:

1. `BroadcastNodeLifecycleService` registers the current process and its scopes.
2. `IBroadcastRegistryStore` returns the active target nodes for a publication.
3. `IBroadcastService` serializes one envelope and calls `IBroadcastTransport` for each target.
4. `IBroadcastReceiver` validates and deserializes the envelope.
5. `IBroadcastLocalDispatcher` admits the payload to the bounded queue for its registered handler.
6. The handler runs in a dependency injection scope created for that delivery.

The in-memory registry is process-local and does not require an advertised HTTP address. `LocalOnlyBroadcastTransport` sends only to the current process.

`WithEntityFrameworkRegistry<TContext>()` stores node and scope registrations in an application-owned `DbContext`. `WithHttpTransport(...)` maps the receiver and sends directly to each registered node address. These providers are the multi-node pair.

## Use Cases

Use Broadcasting for short-lived notifications such as:

- clear a named in-memory cache on every active API node;
- reload a local configuration projection after an administrative change;
- tell every live node to refresh a routing or feature registry;
- run an operational delivery probe.

Use [Messaging](./features-messaging.md) when delivery must survive downtime or be retried from durable storage. Use [Queueing](./features-queueing.md) when one consumer should claim each work item. Use [Application Events](./features-application-events.md) for in-process notification handlers that do not need node discovery.

Do not broadcast large data sets. Publish a small identifier or version and let each node load the current state from its authoritative store.

## Basic Usage

The in-memory setup works in a worker, console application, test host, or a single web process:

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services
	.AddBroadcasting(options => options
		.Scopes("catalog")
		.NodeIdentity("catalog-local"))
	.AddHandler<RefreshCatalog, RefreshCatalogHandler>();

using var host = builder.Build();
await host.StartAsync();

var broadcaster = host.Services.GetRequiredService<IBroadcastService>();
var result = await broadcaster.PublishAsync(
	new RefreshCatalog("products"),
	["catalog"]);

if (result.IsFailure)
{
	Console.Error.WriteLine(result.ToString());
	return;
}

Console.WriteLine($"Accepted by {result.Value.AcceptedCount} node(s).");
await host.StopAsync();

public sealed record RefreshCatalog(string CacheName);

public sealed class RefreshCatalogHandler : IBroadcastHandler<RefreshCatalog>
{
	public Task HandleAsync(
		RefreshCatalog payload,
		BroadcastContext context,
		CancellationToken cancellationToken)
	{
		Console.WriteLine($"Refresh requested for {payload.CacheName}.");
		return Task.CompletedTask;
	}
}
```

The publication reports one accepted node. The handler then prints `Refresh requested for products.` The publication result confirms admission, not completion of the handler.

## Registration model

Every `AddBroadcasting(...)` call contributes to one host-wide registration:

```csharp
builder.Services.AddBroadcasting(options => options
	.Scopes("catalog"))
	.AddHandler<RefreshCatalog, RefreshCatalogHandler>();

builder.Services.AddBroadcasting(options => options
	.Scopes("pricing"))
	.AddHandler<RefreshPrices, RefreshPricesHandler>();
```

The process registers both scopes and both handlers. Calls without a scope use `BroadcastingOptions.DefaultScope`. A later explicit scope replaces an implicit default scope, but an explicitly configured `default` scope remains.

Only one handler can be registered for each payload type. Conflicting registry providers, transports, handler types, address-resolver orders, or HTTP authentication selections fail during configuration.

## Publication results

`PublishAsync(...)` returns `Result<BroadcastResult>`. A successful result contains:

- `BroadcastId` for the envelope;
- normalized `TargetScopes`;
- `StartedUtc` and `CompletedUtc`;
- one `BroadcastNodeDeliveryResult` per selected node;
- aggregate target, response, accepted, failure, unreachable, and expired counts.

A successful `Result` does not mean that every node accepted the payload. Check `Nodes`, `AcceptedCount`, and `FailureCount` when the caller needs per-node evidence.

The method returns a failed `Result` for invalid input or runtime conditions such as disabled Broadcasting, no targets, an unavailable registry, an unregistered sender, a forbidden scope, or serialization failure.

## Multi-node setup

Use a shared registry and a transport for more than one process. The Entity Framework provider requires the application `DbContext` to implement `IBroadcastingContext`:

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
	: DbContext(options), IBroadcastingContext
{
	public DbSet<BroadcastNodeRegistrationEntity> BroadcastNodeRegistrations { get; set; }
	public DbSet<BroadcastNodeScopeEntity> BroadcastNodeScopes { get; set; }
}
```

Configure the shared registry and HTTP transport:

```csharp
builder.Services
	.AddBroadcasting(options => options
		.Scopes("catalog")
		.RegistrationLease(
			renewalInterval: TimeSpan.FromMinutes(1),
			duration: TimeSpan.FromMinutes(3)))
	.WithEntityFrameworkRegistry<AppDbContext>()
	.WithHttpTransport(options => options
		.AdvertisedAddress(builder.Configuration["Broadcasting:AdvertisedAddress"])
		.SharedSecretFromConfiguration(builder.Configuration))
	.AddHandler<RefreshCatalog, RefreshCatalogHandler>();
```

Map devkit endpoints in the web application:

```csharp
app.MapEndpoints();
```

The Entity Framework provider uses `__Broadcasting_NodeRegistrations` and `__Broadcasting_NodeScopes`. Include those entities in the application's migrations.

`WithEntityFrameworkRegistry<TContext>()` enables database-readiness coordination for the selected context. If no `IDatabaseReadyService` is registered, startup continues without the wait.

## HTTP transport security

The advertised address identifies one HTTP or HTTPS process. The resolver rejects wildcard hosts and appends the receiver route, which defaults to `/_bdk/api/broadcasting`. When the host supplies no address, the resolver can use a concrete Kestrel address.

`WithHttpTransport()` accepts anonymous requests by default in both local and hosted development. The receiver runs its own checks before reading the envelope. A failed check returns HTTP 401. The route permits anonymous access at the ASP.NET Core authorization layer, so a host fallback policy alone cannot protect it.

### Use a shared secret

The [multi-node setup](#multi-node-setup) reads `Broadcasting:SharedSecret` for each send and receiver check. Supply the same value to every peer through protected configuration. The following alternatives select a different source.

- `SharedSecret(value)` captures a fixed value at registration, even if you read it from configuration.
- `SharedSecretFromSecret("broadcast-key")` reads a text key through [Secrets](./common-secrets.md). A failed lookup blocks delivery. During rotation, each node accepts only its current value. Different cache lifetimes can cause temporary rejections.

The sender encodes the exact UTF-8 bytes as Base64 in `X-Bdk-Broadcast-Key`. The receiver rejects duplicate or malformed values and compares the decoded bytes in fixed time. By default, `SharedSecret()` and a missing configuration value select an empty secret. A missing or empty header then passes the check. This provides no proof of identity.

On the HTTP transport, `RequireAuthentication()` rejects anonymous peers and blank shared secrets. `RequireHttps()` requires HTTPS in both directions. Approve each peer independently of the registry.

```csharp
builder.Services.AddBroadcasting()
	.WithHttpTransport(options => options
		.RequireAuthentication()
		.RequireHttps()
		.WithTrustedOrigin("https://shipping-b.example.com")
		.SharedSecretFromConfiguration(builder.Configuration));
```

### Migrate sender and receiver authentication

Replace the former `IBroadcastHttpAuthentication` implementation and `WithHttpAuthentication<TAuthentication>()` call in two steps. Keep the existing registry, advertised address, handlers, and `MapEndpoints()` call.

1. Configure the named [HTTP client](./common-utilities-http-clients.md) for outbound requests. Use an [access token](./common-utilities-access-tokens.md) issued for the broadcast audience. An API read token for another audience cannot authorize a broadcast.
2. Select a receiver policy on every node that accepts broadcasts. Register the authentication scheme in the host and configure it to validate the issuer, signature, lifetime, and audience. Preserve the original claim names.

In this example, `shipping-token` identifies the sending application `shipping-service` for the `shipping-broadcast` audience. The host has registered the `PeerTokens` bearer scheme. On the other node, change the trusted origin to the address of its peer.

```csharp
builder.Services.AddHttpClient(HttpBroadcastTransport.ClientName)
	.Configure(client => client
		.WithTrustedOrigin("https://shipping-b.example.com")
		.WithAccessToken("shipping-token"));

builder.Services.AddBroadcasting()
	.WithHttpTransport(options => options
		.RequireBearerToken("shipping-broadcast", "shipping-service", "PeerTokens"));
```

`RequireBearerToken` defaults to the `Bearer` scheme. The same authenticated identity must have the expected `aud` and at least one of `client_id`, `azp`, or `appid`. Every such application claim must match. Configuring the sending client alone leaves the receiver policy unchanged.

For mutual TLS, add `WithClientCertificate("shipping-client")` to the sender and configure the receiving server to request client certificates. On the receiver, `RequireClientCertificate(validate)` takes a `Func<X509Certificate2, bool>` that checks the peer. When you also require a bearer token, both checks must pass.

For custom authorization, call `WithHttpTransport().WithHttpReceiverPolicy<TPolicy>()`. Implement `IBroadcastHttpReceiverPolicy.AuthorizeAsync(HttpContext, CancellationToken)` and return a `ValueTask<Result>`. Use this policy for API keys or Basic authentication. Keep the outbound credentials on the named client.

### Approve peer addresses

Senders with `RequireAuthentication()`, an API key, Basic credentials, bearer token, or client certificate need an approved destination. A trusted origin consists of scheme, host, and effective port. Omit the receiver path.

For dynamic addresses, register an `IBroadcastPeerTrustPolicy` in dependency injection. Its `ApproveAsync(BroadcastNodeRegistration, Uri, CancellationToken)` method checks the resolved destination against a trusted source independent of the registry. A failed result blocks the send. Without an explicit origin list, the policy can approve a peer outside the client's base address.

Once you call `WithTrustedOrigin`, the destination must match the client's base address or one of the listed origins. This restriction also applies to anonymous and shared-secret delivery. A dynamic policy can reject an allowed peer but cannot add another origin.

Broadcast POSTs bypass automatic retries, authentication replays, and chaos rules. A local failure such as denied peer approval or an unavailable credential sets `BroadcastNodeDeliveryResult.IsLocalFailure`. The publisher leaves the peer's consecutive failure count unchanged.

## Delivery limits

The defaults are:

- maximum payload size: 64 KiB;
- delivery timeout: 2 seconds per node;
- maximum concurrent remote deliveries: 16;
- broadcast lifetime: 5 seconds;
- duplicate retention: 10 minutes with a capacity of 1,024 IDs;
- handler queue capacity: 32 per payload type;
- unreachable threshold: 3 consecutive failed deliveries.

`BroadcastingOptions.Validate()` requires positive limits. Duplicate retention must be longer than the default lifetime. When registration leases are enabled, the lease duration must be longer than the renewal interval.

The publisher marks a remote registration inactive after it reaches the configured unreachable threshold. Registration leases provide a second cleanup path for processes that stop without graceful deregistration.

## Diagnostics and operations

`IBroadcastingDiagnostics.GetAsync()` returns registrations grouped by scope. `RemoveAsync(...)` requires an `IBroadcastOperationalAuthorizer`; the default authorizer denies removals.

Add the console commands through the shared builder:

```csharp
builder.Services.AddBroadcasting()
	.AddConsoleCommands();
```

The `broadcasting list` command shows registrations. `broadcasting probe` publishes the built-in `BroadcastProbe` to the default scope. Use `broadcasting probe --scope <name>` for a named scope.

When the dashboard is registered, its Broadcasting page shows the provider-neutral diagnostic snapshot. Register [Metrics](./features-metrics.md) to emit publication, delivery, and handler measurements through the `bdk` meter.

## Dashboard guide

Open Broadcasting at `/_bdk/dashboard/broadcasting` with broadcasting and the [Dashboard](features-presentation-dashboard.md) registered. The page shows the provider-neutral diagnostics snapshot, including active and inactive node counts.

Inspect a node's scopes, receiver, reachability, registration and lease to check whether it can participate in a broadcast. Publication and local-acceptance counters describe activity on the current node; a registration is not proof that every remote delivery succeeded. The toolbar's broadcast button publishes a `BroadcastProbe` to the default scope when broadcasting is enabled.

[![Broadcasting dashboard with node registration, scopes, receiver and lease information](assets/dashboard/21-broadcasting-broadcasting.png)](assets/dashboard/21-broadcasting-broadcasting.png)

Refresh manually or choose an interval to watch registration changes. For per-delivery results, inspect `BroadcastResult` as described above.

## Correlation behavior

Broadcasting copies the current application correlation ID into the envelope. The receiving dispatcher restores that value while it runs the handler. It does not transport the current distributed tracing `TraceId`.

See [Presentation Correlation IDs](./features-presentation-correlationid.md) for the application-wide correlation model.

## Related documentation

- [Common Utilities](./common-utilities.md) contains the low-level Broadcasting reference.
- [Presentation Endpoints](./features-presentation-endpoints.md) explains `MapEndpoints()`.
- [Presentation Dashboard](./features-presentation-dashboard.md) explains dashboard registration.
- [Results](./features-results.md) explains `Result<BroadcastResult>` handling.
