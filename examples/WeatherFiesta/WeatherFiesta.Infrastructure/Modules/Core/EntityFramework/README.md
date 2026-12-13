These database commands should be executed from the solution root folder.

### new migration:

```bash
dotnet ef migrations add Initial --context CoreDbContext --output-dir .\Modules\Core\EntityFramework\Migrations --project .\examples\WeatherFiesta\WeatherFiesta.Infrastructure\WeatherFiesta.Infrastructure.csproj --startup-project .\examples\WeatherFiesta\WeatherFiesta.Presentation.Web.Server\WeatherFiesta.Presentation.Web.Server.csproj --no-build --verbose
```

### update database:

```bash
dotnet ef database update --project .\examples\WeatherFiesta\WeatherFiesta.Infrastructure\WeatherFiesta.Infrastructure.csproj --startup-project .\examples\WeatherFiesta\WeatherFiesta.Presentation.Web.Server\WeatherFiesta.Presentation.Web.Server.csproj --no-build --verbose
```

### generate migrations script:

```bash
dotnet ef migrations script --context CoreDbContext --output .\examples\WeatherFiesta\WeatherFiesta.Infrastructure\Modules\Core\EntityFramework\Migrations\efscript_core.sql --project .\examples\WeatherFiesta\WeatherFiesta.Infrastructure\WeatherFiesta.Infrastructure.csproj --startup-project .\examples\WeatherFiesta\WeatherFiesta.Presentation.Web.Server\WeatherFiesta.Presentation.Web.Server.csproj --idempotent --no-build --verbose
```

### generate emigrations bundle:

```bash
dotnet ef migrations bundle --context CoreDbContext --output .\examples\WeatherFiesta\WeatherFiesta.Infrastructure\Modules\Core\EntityFramework\Migrations\efbundle_core.exe --project .\examples\WeatherFiesta\WeatherFiesta.Infrastructure\WeatherFiesta.Infrastructure.csproj --startup-project .\examples\WeatherFiesta\WeatherFiesta.Presentation.Web.Server\WeatherFiesta.Presentation.Web.Server.csproj --configuration DEBUG --no-build --verbose
```


## Durable metrics

The host selects `AddMetrics(o => o.WithStorage(...).WithEntityFramework<CoreDbContext>().WithBroadcastingControls())`. `CoreDbContext` exposes exactly `MetricsRecords` and `MetricsState`; entity annotations define the two `__Metrics_*` tables without metrics model-builder configuration.

A fresh catalog includes the current node-aware schema. [MetricsStorage.sql](MetricsStorage.sql) creates missing metrics tables and indexes. It refuses the preceding record layout. It does not convert the singleton state key or migrate retained metrics. Existing incompatible metrics tables require an explicit operator replacement; do not reset application catalogs to update this feature.

Keep both tables across restarts. The state store contains the application clear fence, independent run metadata/writer leases, and shared-resource leases. Separate processes can share a logical NodeId while their RunIds remain independent. SQL Server and PostgreSQL support shared node queries and resource coordination.

Configure `NodeIdentity` and `Metrics:Storage` in the server appsettings. Leave NodeId unset for the normalized machine default. Defaults enable ten-second flushing, seven-day retention, and five-minute indexed sweeping. Dashboard refresh reads durable selected views through a short cache. Global controls use Broadcasting and do not persist a desired pause policy.
