# Presentation.Serilog

Configure Serilog for a DevKit host with `AddLogging()` or the existing `ConfigureLogging(...)` overloads. Final logger creation resolves the shared `INodeIdentityProvider` after service registration. Events carry canonical `NodeId` and `RunId` properties that match Metrics and Profiling.

```csharp
using BridgingIT.DevKit.Presentation;
using Microsoft.Extensions.DependencyInjection;

var builder = DevKitApplication.CreateBuilder(args).AddLogging();
builder.Services.AddNodeIdentity(configure: identity => identity.NodeId("ledger-worker-a"));
using var host = builder.Build();
```

The enricher caches immutable properties once per logger. It preserves physical `MachineName` diagnostics and replaces conflicting node/run properties. A reloadable bootstrap logger is upgraded when DI is ready. Early events have no canonical identity unless the application supplies the same provider explicitly.

Application-owned pipelines can use `loggerConfiguration.Enrich.WithNodeIdentity(identities)`. Register that exact provider instance for the consuming features. No additional package is needed.

See [Presentation Logging](../../docs/features-presentation-logging.md) for configuration, bootstrap initialization, runtime levels, and correlation examples.
