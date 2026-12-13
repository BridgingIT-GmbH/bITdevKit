<img class="bdk-doc-icon" src="assets/features/logging.svg" width="32" height="32" alt="" align="right">

# Presentation Logging

> Configure Serilog with the shared node identity and change its global minimum level at runtime.

[TOC]

## Overview

Presentation logging configures Serilog as the host logging provider. It reads sinks, enrichers, and level settings from application configuration, applies devkit noise filters, and creates a `LoggingLevelSwitch` for runtime level changes.

Every configured event carries the canonical `NodeId` and process `RunId` shared with Metrics and Profiling. The feature can also forward log events to an OTLP endpoint and register Console Commands for inspecting or changing the active minimum level.

This feature configures live log emission. [Log Entries](./features-log-entries.md) is the separate persisted-log query and maintenance feature.

## Challenges

ASP.NET Core and worker hosts need the same structured logging setup. If each host configures providers independently, filters, sinks, minimum levels, and OpenTelemetry forwarding drift.

Developers also need to raise or lower logging for a running process without restarting it. The change must affect the same minimum-level control used by the configured Serilog pipeline.

Framework health requests and telemetry transport messages can overwhelm local logs. These known sources need stable filters before host-specific exclusions are added.

## Solution

`ConfigureLogging(...)` registers a Serilog factory, reads the `Serilog` configuration section when application services are available, and replaces the existing Microsoft logging providers with Serilog. `NodeIdentityEnricher` captures the shared identity once for that logger.

The extension creates one `LoggingLevelSwitch`. `LogLevelManager` reads and changes that switch, while the `loglevel` Console Commands expose list, get, and set operations.

`AddLogging()` and `WithLogging()` apply the same setup to `DevKitWebApplication` and `DevKitApplication` builders.

## Key Features

- Canonical `NodeId` and `RunId` for correlation with Metrics and Profiling
- Serilog configuration through `appsettings.json` and other `IConfiguration` providers
- Replacement of the default Microsoft logging providers
- Global minimum level controlled by `LoggingLevelSwitch`
- Runtime `loglevel list`, `loglevel get`, and `loglevel set` commands
- Default filters for health and telemetry noise
- Additional Serilog expression filters supplied by the host
- Optional Serilog self-log output to `Console.Error`
- Optional OTLP log forwarding
- Configuration-based and code-based logger overloads
- Bootstrap logger upgrade and preservation of an application-owned final logger

## Architecture

The logging path has five parts:

1. A host or devkit builder calls `ConfigureLogging(...)` or `AddLogging()`.
2. The existing shared `AddNodeIdentity(...)` registration binds `NodeIdentity` configuration without resolving the provider.
3. After service registration, Serilog creates its final logger and resolves the application's `INodeIdentityProvider`.
4. `NodeIdentityEnricher` caches immutable properties. Each event receives `NodeId` and `RunId` without service resolution, normalization, or property allocation.
5. `LoggingLevelSwitch` controls the minimum level used by `LogLevelManager` and the optional Console Commands.

Repeated setup on one service collection registers the pipeline once. A reloadable bootstrap logger is upgraded during final initialization. An application-owned final logger remains under the application's control.

The configuration-based overloads skip logger setup during build-time OpenAPI generation. This avoids starting normal logging infrastructure for that tool path.

## Use Cases

Use Presentation logging when a web or generic host wants the repository's Serilog defaults, runtime log-level commands, and optional OTLP forwarding.

Use the configuration overload for normal applications. Use the custom action overload when the host must define every sink and enricher in code.

Use [Log Entries](./features-log-entries.md) when the application must persist logs and query them through an application service, endpoints, or the dashboard. Serilog configuration alone does not add persisted log storage.

## Basic Usage

Add a Serilog section to the host configuration:

```json
{
	"Serilog": {
		"MinimumLevel": {
			"Default": "Information",
			"Override": {
				"Microsoft": "Warning"
			}
		},
		"WriteTo": [
			{
				"Name": "Console"
			}
		]
	}
}
```

Configure a devkit web host and write a structured log event:

```csharp
using BridgingIT.DevKit.Presentation.Web;

var builder = DevKitWebApplication.CreateBuilder(args)
	.AddConfiguration()
	.AddLogging();

var app = builder.Build();

app.MapGet("/inventory/{id}", (string id, ILogger<Program> logger) =>
{
	logger.LogInformation("Inventory item {InventoryItemId} requested", id);
	return Results.Ok(new { id });
});

app.Run();
```

A request to `/inventory/42` returns `{ "id": "42" }`. Its Information event includes `InventoryItemId`, the canonical `NodeId`, and the current `RunId`.

## Node and run correlation

Configure one logical node for logs, Metrics, and Profiling:

```json
{
    "NodeIdentity": {
        "NodeId": "ledger-api-a",
        "DisplayName": "Ledger API A"
    }
}
```

The shared provider normalizes this value to `ledger_api_a`. Without an override, it normalizes the machine name. The logical node remains stable across process restarts. `RunId` identifies one process execution, using the same lowercase 32-digit GUID representation as metric tags and Profiling run keys.

`AddLogging()` registers identity without enabling Metrics or Profiling. A later fluent override remains effective until the host resolves the descriptor:

```csharp
builder.Services.AddNodeIdentity(
    builder.Configuration.GetSection("NodeIdentity"),
    identity => identity.NodeId("ledger-api-a"));
```

The final logger resolves the same singleton as the other features, including an explicitly registered `INodeIdentityProvider`. Complete identity configuration before building the host. A resolved descriptor is frozen; later mutation fails instead of assigning logs to a different node.

`NodeId` and `RunId` identify the producing process. The enricher replaces conflicting values from message arguments, child loggers, configuration, or `LogContext`. Keep the standard `WithMachineName` enricher for physical-host diagnostics. `MachineName` can differ from the logical node and does not determine correlation.

Match log timestamps to metric observation intervals by `NodeId`. Include `RunId` when separating overlapping processes or restarts. Existing log property bags retain these fields without a new table or dashboard. Text sinks display them when their output template includes `{NodeId}` and `{RunId}`; structured sinks retain them as event properties.

## Standard host registration

For a standard `WebApplicationBuilder`, configure the generic host:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Host.ConfigureAppConfiguration();
builder.Host.ConfigureLogging(builder.Configuration);
```

Pass extra Serilog expression filters when the host has noisy routes or sources:

```csharp
builder.Host.ConfigureLogging(
	builder.Configuration,
	exclusionPatterns:
	[
		"RequestPath like '/internal/poll%'",
		"SourceContext = 'Inventory.NoisyClient'"
	]);
```

The devkit always adds these filters before host filters:

- `RequestPath like '/health%'`;
- `RequestPath like '/api/events/raw'`;
- `StartsWith(@Message, 'Execution attempt. Source')`.

The filters use Serilog.Expressions syntax. An invalid expression fails logger creation.

## Custom logger configuration

Use the action overload when configuration should not define the Serilog pipeline:

```csharp
builder.Host.ConfigureLogging(
	configuration => configuration
		.Enrich.FromLogContext()
		.WriteTo.Console(),
	logEventLevel: LogEventLevel.Information);
```

This overload does not call `ReadFrom.Configuration(...)` and does not add the default devkit exclusion filters. The callback must configure the required sinks and optional enrichers. The DevKit appends canonical node enrichment after the callback.

## Runtime log levels

The configuration overload reads the initial level from `Serilog:MinimumLevel:Default`. If the value is missing or does not parse as `LogEventLevel`, the switch starts at `Debug`.

When `registerLogCommands` is `true`, logging registers these commands:

- `loglevel list` lists the Serilog levels;
- `loglevel get` shows the current level;
- `loglevel set <name>` changes the level.

`log` is an alias for the `loglevel` group. The commands become reachable through a configured [Console Commands](./features-presentation-console-commands.md) host.

The change is process-local and lasts until the process stops or another command changes it. The feature does not write the new level back to configuration.

Application code can also use `LogLevelManager`:

```csharp
var manager = new LogLevelManager(LogLevelSwitchProvider.GetControlSwitch());
manager.SetLevel(LogEventLevel.Warning);
```

`LogLevelManager.SetLevel(string)` parses names without case sensitivity and throws `ArgumentException` for an invalid name.

## OpenTelemetry forwarding

When `OTEL_EXPORTER_OTLP_ENDPOINT` has a value, the configuration-based setup adds the Serilog OpenTelemetry sink:

```text
OTEL_EXPORTER_OTLP_ENDPOINT=https://collector.example.com:4317
OTEL_EXPORTER_OTLP_HEADERS=api-key=secret,tenant=inventory
OTEL_RESOURCE_ATTRIBUTES=service.name=inventory-api,deployment.environment=production
```

The sink starts with `service.name=presentation-web-server`. A `service.name` entry in `OTEL_RESOURCE_ATTRIBUTES` replaces that value.

Both header and resource-attribute settings accept comma-separated `key=value` pairs. Empty settings are allowed. A pair without a non-empty key and value throws during logger setup.

The `IHostBuilder.ConfigureLogging(...)` overload adds the OTLP sink only when its optional `configuration` argument is supplied. `AddLogging()` supplies the devkit builder configuration.

Do not put secrets directly in committed settings. Supply OTLP headers through a protected deployment source.

## Self-log diagnostics

Set `selfLogEnabled` to write Serilog internal diagnostic messages to `Console.Error`:

```csharp
var builder = DevKitWebApplication.CreateBuilder(args)
	.AddLogging(selfLogEnabled: true);
```

Use this while diagnosing sink or configuration problems. Serilog self-log output bypasses the configured logger and may be noisy.

## Bootstrap and application-owned loggers

For early startup diagnostics, use a reloadable bootstrap logger:

```csharp
using Serilog;

Log.Logger = new LoggerConfiguration()
    .Enrich.WithProperty("Bootstrap", true)
    .WriteTo.Console()
    .CreateBootstrapLogger();

var builder = DevKitWebApplication.CreateBuilder(args)
    .AddConfiguration()
    .AddLogging();
var app = builder.Build();
```

Events before DI initialization have no canonical node or run properties. The `Bootstrap` flag makes that limitation explicit. Final host initialization replaces the bootstrap pipeline and adds the configured identity. Configure final sinks through appsettings or the existing custom-action overload. This follows [Serilog's two-stage initialization](https://github.com/serilog/serilog-aspnetcore#two-stage-initialization).

If startup events also need canonical identity, create one `NodeIdentityProvider` from completed configuration, register that same instance as `INodeIdentityProvider`, and pass it to the enricher. Do not construct a second provider from an independently derived machine name.

An application-owned final logger created with `CreateLogger()` remains unchanged by DevKit setup. Its owner must configure the enricher using that same registered provider:

```csharp
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

var identities = new NodeIdentityProvider(new NodeIdentityOptions
{
    NodeId = "ledger-api-a"
});
builder.Services.AddSingleton<INodeIdentityProvider>(identities);

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .Enrich.WithNodeIdentity(identities)
    .WriteTo.Console()
    .CreateLogger();
builder.Services.AddSerilog(Log.Logger, dispose: true);
```

The DevKit does not clear providers or register runtime log-level commands for an application-owned final logger. Use one owner for the global logger. `WithNodeIdentity(...)` is the Serilog enrichment extension for that existing pipeline, rather than a separate host registration API.

## Dashboard log inspection

With a persistence sink, `ILogEntryService` and the [Dashboard](features-presentation-dashboard.md) registered, inspect Logs, Errors and Logs Stream without accessing the sink's database schema. The [Log Entries dashboard guide](features-log-entries.md#dashboard-guide) shows searchable log rows, related-error context and the live terminal, with screenshots of each page.

## Indexed incident filters

The SQL Server log reader can select a logical node and an optional process run before paging. Existing log tables remain usable without this option. An older row with no identity remains visible in unscoped searches. A node filter excludes that row.

1. Set `@schema` in [EnableIncidentFilters.sql](../src/Infrastructure.EntityFramework.SqlServer/Logging/EnableIncidentFilters.sql) to the existing log schema. Run the script against the log database during a planned maintenance window. It adds two nullable columns and two indexes. Creating the indexes can take locks on a busy table. Repeating the script checks the schema again.
2. Keep the DevKit node enricher active. Append the following entries to the SQL sink's `columnOptionsSection.additionalColumns` array. Preserve all other column mappings.

```json
[
  { "ColumnName": "NodeId", "PropertyName": "NodeId", "DataType": "NVarChar", "DataLength": 128, "AllowNull": true },
  { "ColumnName": "RunId", "PropertyName": "RunId", "DataType": "Char", "DataLength": 32, "AllowNull": true }
]
```

3. Enable filtering on the existing reader registration. Here `AuditContext` implements `ILoggingContext`.

```csharp
services.AddLogEntryServices<AuditContext>().WithIncidentFilters();
```

4. Emit one event on `worker_a`. Check that the row contains the exact `NodeId` and 32 lowercase hexadecimal digits for `RunId`. Open **Logs** with the corresponding UTC bounds and `nodeId=worker_a`. Verify that the event appears. Change `nodeId` to another node and repeat. The event should disappear. Check **Errors** with an Error-level event.

Incident links use `from`, `to` and `incident=true`. The upper bound is exclusive. Logs select all levels and Errors select Error and above. Ordinary date-only log searches keep their inclusive end. A direct scoped request fails closed when the provider cannot verify the indexes.

To roll back, remove `WithIncidentFilters()`, then remove the two additional sink mappings. Leaving the nullable columns and indexes in place keeps older application instances compatible. Remove them separately only when no writer or reader needs them.

## Related documentation

- [Presentation Host](./features-presentation.md) covers devkit builder composition.
- [Presentation configuration](./features-presentation-configuration.md) covers the provider sequence used to load Serilog settings.
- [Console Commands](./features-presentation-console-commands.md) covers command registration and invocation.
- [Log Entries](./features-log-entries.md) covers persisted log access and maintenance.
- [Presentation Correlation IDs](./features-presentation-correlationid.md) covers correlation values in structured logs.
