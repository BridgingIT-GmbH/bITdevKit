# WeatherFiesta

Weather dashboard module built on [bITdevKit](../../README.md). Demonstrates ActiveEntity pattern, service agent abstraction, subscription plans, and the full IRequester pipeline.

## Overview

WeatherFiesta lets authenticated users subscribe to cities, view current weather and forecasts, receive alerts and recommendations, and export data. A subscription plan system gates features like city limits, forecast depth, comparison, and export.

Weather data comes from [Open-Meteo](https://open-meteo.com/). The typed HTTP client reads its [API key from SQL Server](#open-meteo-api-key-in-sql-server) for forecasts, city searches, city lookups and health checks.

## Architecture

Clean Onion / Modular vertical slices:

```
Domain          →  Aggregates, Value Objects, Enumerations, Specifications, Domain Events, Rules
Application     →  Commands, Queries, Models, Abstractions (IWeatherAgent, IWeatherGeocodingClient), Tasks
Infrastructure  →  EF Core (CoreDbContext, configurations), OpenMeteo client, WeatherAgent implementation
Presentation    →  Minimal API endpoints, CoreModule registration
```

### Domain

| Artifact | Examples |
|---|---|
| **Aggregates / Entities** | `City`, `UserCity`, `UserProfile`, `UserSubscription`, `CurrentWeather`, `WeatherForecast`, `HourlyForecast`, `WeatherAlert`, `WeatherRecommendation` |
| **Value Objects** | `Location` (latitude/longitude) |
| **Enumerations** | `TemperatureUnit`, `WindSpeedUnit`, `WeatherConditionCode` (WMO codes), `AlertType`, `AlertSeverity`, `RecommendationCategory`, `RecommendationSeverity`, `SubscriptionPlan`, `SubscriptionStatus`, `SubscriptionBillingCycle` |
| **Specifications** | `CitySpecifications`, `UserSubscriptionSpecifications` |
| **Domain Events** | `CityCreatedDomainEvent` |
| **Rules** | `WeatherRuleEngine` — generates alerts and recommendations from weather data |

### Application

| Artifact | Purpose |
|---|---|
| **Commands** | `CityCreateCommand`, `CityUnsubscribeCommand`, `CityIngestCommand`, `SetPrimaryCityCommand`, `ReorderCitiesCommand`, `UserProfileUpdateCommand`, `UserPreferencesUpdateCommand`, `UserDeleteCommand`, `AdminCityCreateCommand`, `AdminCityUpdateCommand`, `AdminCityDeleteCommand`, `AdminCityIngestCommand`, `AdminCityWeatherResetCommand`, `AdminUserSubscriptionUpdateCommand` |
| **Queries** | `CitySuggestionQuery`, `UserCitiesQuery`, `CityWeatherQuery`, `CitySunQuery`, `CityAlertsQuery`, `CityCompareQuery`, `CityExportQuery`, `CityWeatherExportQuery`, `CityRecommendationsQuery`, `DashboardQuery`, `UserProfileQuery`, `UserPreferencesQuery`, `UserSubscriptionQuery`, `AdminCitiesQuery`, `AdminCitySubscriptionsQuery`, `AdminUserSubscriptionsQuery`, `AdminUserSubscriptionQuery` |
| **Models (DTOs)** | `CityModel`, `UserCityModel`, `CitySuggestionModel`, `CurrentWeatherModel`, `WeatherForecastModel`, `HourlyForecastModel`, `WeatherAlertModel`, `WeatherRecommendationModel`, `DashboardModel`, `UserProfileModel`, `UnitPreferencesModel`, `UserSubscriptionModel`, `AdminCityModel`, `AdminCityCreateModel`, `AdminCityUpdateModel`, `AdminCitySubscriptionModel` |
| **Abstractions** | `IWeatherAgent` — ingests weather data; `IWeatherGeocodingClient` — city search/geocoding |
| **Tasks** | `WeatherIngestionJob` (Jobs scheduled weather ingestion), `WeatherCleanupJob` (Jobs scheduled weather retention cleanup), `CoreSubscriptionSeederTask` (seeds default subscriptions on startup) |
| **Messages** | `WeatherActivityMessage` / `WeatherActivityMessageHandler` |

### Infrastructure

| Artifact | Purpose |
|---|---|
| **EF Core** | `CoreDbContext` with entity type configurations for all aggregates |
| **Configurations** | `CityEntityTypeConfiguration`, `UserCityEntityTypeConfiguration`, `UserProfileEntityTypeConfiguration`, `UserSubscriptionEntityTypeConfiguration`, `CurrentWeatherEntityTypeConfiguration`, `WeatherForecastEntityTypeConfiguration` |
| **OpenMeteo** | `OpenMeteoClient` (HTTP), `OpenMeteoWeatherAgent` (implements `IWeatherAgent`), `WeatherGeocodingClientAdapter` (implements `IWeatherGeocodingClient`), `IOpenMeteoClient`, `GeocodingResult`, `WeatherData` |

### Presentation

| Artifact | Purpose |
|---|---|
| **Endpoints** | `CoreCityEndpoints`, `CoreWeatherEndpoints`, `CoreUserEndpoints`, `CoreDashboardEndpoints`, `CoreAdminEndpoints`, `CoreSubscriptionEndpoints` |
| **Module** | `CoreModule` — registers all services, DbContext, Jobs scheduler, startup tasks |
| **Configuration** | `CoreModuleConfiguration` with `OpenMeteoOptions` |
| **Mapping** | `CoreModuleMapperRegister` (Mapster profiles) |

## Application caching

`CitySuggestionQuery` uses `CitySuggestionService` to read public geocoding results from the `city-suggestions` collection. The key combines the optional two-letter country code and trimmed search text. Matching is case-insensitive, and searches accept three to 200 characters. Successful empty searches are ordinary cached empty results; source failures are returned as failures and are retried by a later request.

The `core` provider stores entries in SQL Server through `CoreDbContext`. Shared-store coordination admits one source owner for matching requests across application nodes using that database. The default absolute lifetime is six hours, with a collection ceiling of 1,000 entries and 16 MiB. Every response receives new model and list instances, so callers can edit their responses without changing another request's result.

```csharp
// Search text and country are normalized before collection lookup.
var result = await suggestions.SearchAsync(" Haarlem ", "nl", cancellationToken);
if (result.IsSuccess)
{
    // This list and its models belong to this caller.
    foreach (var city in result.Value)
    {
        Console.WriteLine($"{city.Name}, {city.CountryCode}");
    }
}
```

Host configuration overrides collection settings under `Caching:Application`:

```json
{
  "Caching": {
    "Application": {
      "Collections": {
        "city-suggestions": {
          "Expiration": { "AbsoluteTtl": "01:00:00" },
          "Limits": { "MaxEntries": 500 }
        }
      }
    }
  }
}
```

In local development, the administrator dashboard exposes **Caching** at `/_bdk/dashboard/caching`, with collections, entry keys, diagnostics, shared loads and operations. Key and dimension display is enabled within the administrator dashboard. Metric history is enabled with finite retention. The geocoding endpoint at `/api/core/cities/suggestions` retains its normal authentication requirement.

`CoreDbContext` implements `IApplicationCachingContext`, which enriches the model with the annotated `__Caching_*` tables. Local database creation includes those tables. Persistent deployments deploy the consumer context's EF schema before signaling its named `CoreDbContext` readiness gate. `AddSqlServerDbContext(...).WithDbContextFactory()` supplies an independently owned context for each native cache call from the shared SQL Server configuration, without request transactions or scoped save interceptors.

## Open-Meteo API key in SQL Server

[CoreModule](WeatherFiesta.Presentation.Web.Server/Modules/Core/CoreModule.cs) registers [Secrets](../../docs/common-secrets.md) on the existing SQL Server `CoreDbContext`. After the database is ready, the startup task inserts `open-meteo-api-key` if it is missing. The master key under `Secrets:Encryption:Keys:demo` in [appsettings.json](WeatherFiesta.Presentation.Web.Server/appsettings.json) encrypts the stored value. The sample uses no certificate.

If your local development database predates the Secrets tables, stop WeatherFiesta, back up any data you want to keep and drop the sample database. On the next local development startup, WeatherFiesta creates the database with the Secrets tables.

[AddOpenMeteo](WeatherFiesta.Presentation.Web.Server/Modules/Core/CoreModuleExtensions.cs) calls `WithApiKeyFromSecret("open-meteo-api-key", ApiKeyLocation.Query, api.ApiKeyQueryParameterName)`. The [HTTP client](../../docs/common-utilities-http-clients.md#send-an-api-key-in-a-header-or-query-parameter) adds the key once to each request to the configured HTTPS origins. If the key is unavailable, the request fails before it reaches Open-Meteo.

The [free API](https://open-meteo.com/en/pricing) needs no credentials. Its forecast endpoint redirects requests containing `apikey` to the customer service. The sample overrides the query name to `api_key` so you can exercise SQL retrieval and query encoding without a subscription. The free service ignores this demo parameter.

To try rotation with disposable data, sign in as an administrator in Development. Open **Secrets**, replace `open-meteo-api-key` and trigger a weather refresh. **Integrations** shows activity for `open-meteo`. Updating the seed in configuration leaves the existing SQL value intact.

**Both checked-in keys are public examples.** Before using a real key, follow these steps.

1. Under `Modules:Core:OpenMeteo`, set `ApiKeyQueryParameterName` to `apikey`. Use the [customer forecast](https://open-meteo.com/en/docs) host `customer-api.open-meteo.com` for `ForecastBaseUrl` and the [customer geocoding](https://open-meteo.com/en/docs/geocoding-api) host `customer-geocoding-api.open-meteo.com` for `GeocodingBaseUrl` and `LookupBaseUrl`. Keep the existing paths. Redact query strings in proxy logs and traces.
2. Set `Secrets__Encryption__ActiveKeyId` to a new ID such as `private01`. Supply a random 32-byte Base64 master key in `Secrets__Encryption__Keys__private01` through protected configuration. Keep previous keys available for retained versions.
3. On a new database, supply the API key through `Secrets__Seeds__0__Value` before first startup. If `open-meteo-api-key` exists, replace its value through Secrets.

## Key Patterns

### ActiveEntity (not IGenericRepository)

Domain entities extend `ActiveEntity<TEntity, TId>` and implement `IAuditable`, `IConcurrency`:

```csharp
public class City : ActiveEntity<City, CityId>, IAuditable, IConcurrency
{
    public string Name { get; set; }
    public string CountryCode { get; set; }
    public Location Location { get; set; }
    public AuditState AuditState { get; set; } = new();
    public Guid ConcurrencyVersion { get; set; }
}
```

ActiveEntity provides built-in domain event publishing, audit state tracking, and typed IDs via `[TypedEntityId<Guid>]`.

### Service Agent Abstraction

Application defines `IWeatherAgent` and `IWeatherGeocodingClient`. Infrastructure implements them with OpenMeteo HTTP calls. Business logic never depends on external APIs directly.

### IRequester Pipeline

All commands/queries flow through `IRequester` with these behaviors (in order):

1. **Metrics** — request metrics collection
2. **Tracing** — distributed tracing
3. **ModuleScope** — module-scoped service resolution
4. **DatabaseTransaction** — automatic transaction management
5. **Validation** — FluentValidation pipeline
6. **Retry** — automatic retry on transient failures
7. **Timeout** — request timeout enforcement

### Domain Specifications

Queries use `CitySpecifications` and `UserSubscriptionSpecifications` for reusable, testable query logic against the domain model.

### Subscription Plans

| Plan | Max Cities | Max Forecast Days | Comparison | Export |
|---|---|---|---|---|
| **Free** | 3 | 7 | No | No |
| **Basic** | 10 | 16 | Yes | Yes |
| **Pro** | 25 | 16 | Yes | Yes |
| **Enterprise** | Unlimited | 16 | Yes | Yes |

Each plan has a `SubscriptionPlanDetails` with `MaxCities`, `MaxForecastDays`, `AllowsComparison`, `AllowsExport`. The `SubscriptionSeederTask` assigns the configured default plan to new users.

## API Endpoints

Base URL: `https://localhost:5001`

### City Endpoints (`api/core/cities`)

| Method | Route | Description |
|---|---|---|
| GET | `/api/core/cities/suggestions?search={search}&countryCode={countryCode}` | City suggestions via geocoding |
| POST | `/api/core/cities` | Create city and subscribe current user |
| GET | `/api/core/cities` | List user's city subscriptions with weather |
| DELETE | `/api/core/cities/{cityId}` | Unsubscribe from a city |
| PUT | `/api/core/cities/{cityId}/primary` | Set primary city |
| PUT | `/api/core/cities/reorder` | Reorder city subscriptions |
| GET | `/api/core/cities/{cityId}/weather?forecastDays={days}` | Weather + forecasts for a city |
| POST | `/api/core/cities/{cityId}/ingest` | Trigger weather data ingestion |

### Weather Endpoints (`api/core/cities`)

| Method | Route | Description |
|---|---|---|
| GET | `/api/core/cities/alerts` | Weather alerts for all subscribed cities |
| GET | `/api/core/cities/{cityId}/sun?days={days}` | Sunrise/sunset data |
| POST | `/api/core/cities/compare` | Compare weather across cities (body: city IDs) |
| GET | `/api/core/cities/export` | Export all subscribed cities weather as CSV |
| GET | `/api/core/cities/{cityId}/weather/export?days={days}` | Export forecast for specific city |
| GET | `/api/core/cities/{cityId}/recommendations` | Weather recommendations |

### User Endpoints (`api/core/users`)

| Method | Route | Description |
|---|---|---|
| GET | `/api/core/users/me` | Get current user profile |
| PUT | `/api/core/users/me` | Update profile |
| GET | `/api/core/users/preferences` | Get unit preferences |
| PUT | `/api/core/users/preferences` | Update unit preferences |
| DELETE | `/api/core/users/me` | Soft-delete user and all data |

### Dashboard Endpoint

| Method | Route | Description |
|---|---|---|
| GET | `/api/core/dashboard` | Full dashboard: cities, highlights, alerts, recommendations |

### Admin Endpoints (`api/core/admin/cities`) — requires `CoreAdmin` role

| Method | Route | Description |
|---|---|---|
| POST | `/api/core/admin/cities` | Create city (no geocoding) |
| PUT | `/api/core/admin/cities/{cityId}` | Update city details |
| DELETE | `/api/core/admin/cities/{cityId}` | Hard-delete city + all data |
| GET | `/api/core/admin/cities` | List all cities with subscription counts |
| GET | `/api/core/admin/cities/{cityId}/subscriptions` | List city subscriptions (incl. soft-deleted) |
| POST | `/api/core/admin/cities/{cityId}/ingest` | Ingest weather (no subscription check) |
| DELETE | `/api/core/admin/cities/{cityId}/weather` | Delete all weather data for city |

### Subscription Endpoints

| Method | Route | Description |
|---|---|---|
| GET | `/api/core/users/subscription` | Get current user's subscription |
| GET | `/api/core/admin/subscriptions` | List all subscriptions (admin) |
| GET | `/api/core/admin/subscriptions/{userId}` | Get user subscription (admin) |
| PUT | `/api/core/admin/subscriptions/{userId}` | Update user subscription (admin) |

## Configuration

`CoreModuleConfiguration` reads the `Modules:Core` section in `appsettings.json`. The top-level `Secrets` section configures [encryption and the API key seed](#open-meteo-api-key-in-sql-server).

```json
{
  "Modules": {
    "Core": {
      "ConnectionStrings": {
        "Default": "Server=...;Database=WeatherFiesta;..."
      },
      "StaleThresholdMinutes": 60,
      "Jobs": {
        "IngestionCron": "*/30 * * * *",
        "CleanupCron": "*/5 * * * *",
        "CleanupRetentionDays": 31
      },
      "ForecastDays": 16,
      "GeocodingMinQueryLength": 3,
      "ComparisonMaxCities": 10,
      "DefaultPlan": "Free",
      "OpenMeteo": {
        "ApiKeyQueryParameterName": "api_key",
        "GeocodingBaseUrl": "https://geocoding-api.open-meteo.com/v1",
        "ForecastBaseUrl": "https://api.open-meteo.com/v1/forecast",
        "LookupBaseUrl": "https://geocoding-api.open-meteo.com/v1/get",
        "TimeoutSeconds": 10,
        "RetryCount": 3,
        "RetryDelayMs": 1000,
        "InterCallDelayMs": 100
      }
    }
  }
}
```

## Running the App

```bash
# From repo root
dotnet run --project examples/WeatherFiesta/WeatherFiesta.Presentation.Web.Server

# Or via HTTPS
dotnet run --project examples/WeatherFiesta/WeatherFiesta.Presentation.Web.Server --urls https://localhost:5001
```

### FakeIdentityProvider

In Development mode, a `FakeIdentityProvider` is registered with Star Wars test users. Token endpoint:

```
POST /_bdk/api/identity/connect/token
Content-Type: application/x-www-form-urlencoded

grant_type=password&username=luke.skywalker&password=password&client_id=weatherfiesta-api&scope=openid profile email offline_access
```

Available users: `luke.skywalker`, `leia.organa`, `han.solo`, `darth.vader`, etc. (all with password `password`).

### API Documentation

- OpenAPI spec: `https://localhost:5001/openapi.json`
- Scalar UI: `https://localhost:5001/scalar/`

### API requests

**Core > API Requests** at `/_bdk/dashboard/app/core/api-requests` is a separate HTTP workload page. Choose Cities, City weather, or Cities and weather, set 1–100 requests and 1–8 concurrent calls, then select **Send requests**. It calls the backend API directly from the browser and remains usable when Profiling is disabled. **Cancel requests** aborts active calls and stops sending the remaining requests.

The runner uses the API access token saved by your dashboard sign-in. **API access** accepts an optional bearer token override for other authentication setups. Tokens stay in the page and are not saved to browser storage. Weather workloads first make one city lookup request, then rotate across that API user's subscribed cities; the configured count excludes the lookup. Subscribe to a city before running weather requests, or choose Cities to profile city-list reads. The workload does not trigger ingestion or an external weather API.

Results show the HTTP status and browser duration through receipt of the response body. When a response contains `X-Request-Profiling-Id`, its eye button opens the request profile. Profiling records appear after normal periodic persistence. The runner does not flush the writer.

### Profiling

File locations `documents` and `attachments`, document archive clients and blob clients also enable operation profiling behaviors. Their storage calls appear as segments within existing request/job profiles or as independent storage operations. Use logical location, document client/type and blob store/container dimensions to filter or compare workloads; individual paths and keys are not captured.

Open **BDK > Profiling > Timeline** for a live kind-by-time overview. Choose a 15-minute, 30-minute, hour, 12-hour, day, week or month window, or set UTC bounds. Kind, key-contains and node filters are remembered; boxes open execution details or a paged selection for dense activity. Dashboard storage action URLs allow nested business profiling while their HTTP requests and ordinary polling remain excluded.

Open **BDK > Profiling > Insights** to rank operations by p95, accumulated completed time, frequency or root failure rate. Inspect completed latency sample counts and open segment bottlenecks, execution details or comparisons in dialogs. Filters and ranking are remembered. Empty dates select the last 15 minutes; rankings cover the complete bounded retained selection before applying the row limit.

Open **Core > Profiling Lab** at `/_bdk/dashboard/app/core/profiling` after signing in as an administrator. The page runs stored-weather reviews and links directly to their operation details. It also shows Runtime session status, persistence backlog, and the executing node.

1. Click **Start Runtime session** to observe the process for two minutes. Click **Take snapshot** for a baseline.
2. Run one city review with two read passes. Inspect `LoadCities`, repeated `ReadWeather`, and `Summarize` segments. Requester and Active Entity segments appear beneath their caller.
3. Increase **Operations** to four and **Concurrency** to two. Each dashboard action uses its own database scope. The page allows at most ten operations and four concurrent actions per burst. **Cancel running reviews** aborts active calls and stops dispatching the remaining actions.
4. Open **City reviews** and compare Slow, Recent, and By count. Group by `cityLimit` and `repetitions` to compare matching work. Follow the executing-node link to filter that process.
5. Take another Runtime snapshot. Open an operation detail to inspect overlapping Runtime observations on the same process. Runtime CPU and memory do not measure the resources attributable to that operation.
6. Click **Dispatch orchestration**, then follow **Job history**. The scheduler, orchestration actions, and independent message and queue consumers all participate through optional profiling behaviors. The normal weather ingestion job also captures its pipeline steps.
7. When CPU and allocation pressure is intended, click **Dispatch Runtime stress job**. This manually queues the existing development-only workload. Stop the Runtime session when the comparison is complete.

The review loads the registered city list, then reads stored weather for up to ten selected cities over one to five passes. It does not modify city or weather records or call an external weather API. Missing weather increments `missingWeather` and produces failed `ReadWeather` invocations while the partial review can complete. Completed profiles become visible after the periodic writer runs. The page does not flush the writer.

For the same work through the HTTP adapter, send an administrator-authenticated `POST /api/core/profiling/review` with:

```json
{"cityLimit":3,"repetitions":2}
```

The response's `operationId` matches `X-Request-Profiling-Id`. Find that ID in **Requests** to inspect HTTP status, response bytes, and nested work. This example endpoint is mapped when Operation and Request Profiling are enabled. Dashboard review actions instead own `Service` operations because dashboard paths are excluded from HTTP capture. Both use `weather:city-review`, with typed `cityLimit`, `repetitions`, and `source` dimensions and city/read/missing-weather measurements.

Development enables Runtime, Operation and Request Profiling with the in-memory provider. The dashboard keeps its existing OpenID Connect authentication and Administrators role requirement. Profiling and its dashboard are disabled outside Development.

The registration in [Program.cs](WeatherFiesta.Presentation.Web.Server/Program.cs) is:

```csharp
builder.Services.AddProfiling(o => o.Enabled(builder.Environment.IsDevelopment()))
	.WithRuntimeProfiling()
	.WithOperationProfiling()
	.WithRequestProfiling(o => o.StripPathPrefix("/api"))
	.AddConsoleCommands(builder.Environment.IsDevelopment());
```

Eligible API requests are captured by default. The shared defaults select in-memory storage and exclude `/_bdk/**`, `/health*`, `/swagger/**`, `/scalar/**`, `/openapi/**`, `/.well-known*` and `/.well-known/**`. The outer middleware follows request correlation; the exception observer runs after exception handling and before routing. The default operation key uses the matched route template and strips `/api`, so city IDs share the `/core/cities/{cityId}/weather` group. Unmatched routes fall back to their incoming path. The recorded HTTP path retains `/api` and actual route arguments; explicit handler keys take precedence. Completed records become visible after periodic persistence; dashboard reads do not force a flush. In-memory history belongs to this process and is lost when it exits.

Core's seven Active Entity registrations include `AddProfilingBehavior()`. Entity operations contribute segments such as `activeentity:City:FindAll` to the current HTTP or job operation. The city review nests entity reads beneath `ReadWeather`. The compare endpoint's `Query` segment contains the entity work performed by its handler. Outside an active operation, entity calls own independent operations. Disabled or omitted Profiling registration leaves entity execution unchanged.

Requester registers `ProfilingRequestBehavior<,>` before its other behaviors. Notifier registers `ProfilingNotificationBehavior<,>` and `ProfilingNotificationHandlerBehavior<,>`. A request such as `requester:CityCompareQuery` contributes a segment beneath `Query`; awaited notifications include individual handler segments. Fire-and-forget notification handlers own independent operations. These registrations remain usable when Profiling is disabled or omitted.

Messaging and Queueing register `MessageHandlerProfilingBehavior` and `QueueHandlerProfilingBehavior` before their other handler behaviors. Hello-world message and queue handlers create independent consumer operations with their executing-node identity. Their nested work contributes segments; producer capture and consumer capture retain separate ownership. Profiling timing excludes queue residence and transport acknowledgement. Use the Operations view's **Exact node GUID** filter for that process's records.

1. Sign in to `/_bdk/dashboard` as an administrator. Runtime, Operations and Requests are separate profiling views.
2. Call `GET /api/core/cities/alerts`, then copy its `X-Request-Profiling-Id` response header into **Find exact ID** on the Requests view. The record includes the default `/core/cities/alerts` key, HTTP status/method, duration and response-byte quality.
3. With a subscription that allows comparison, call `POST /api/core/cities/compare` with a JSON array of city IDs. [WeatherEndpoints.cs](WeatherFiesta.Presentation.Web.Server/Modules/Core/Endpoints/WeatherEndpoints.cs) sets `weather:compare`, the numeric `cityCount` dimension and a `Query` segment. Group by `cityCount` to compare matching workloads. A rejected comparison also records the failed segment while preserving its business response.
4. Start a Runtime profiling session and manually dispatch `core_profiling_stress` from the Jobs dashboard. The development-only [WeatherProfilingStressJob](WeatherFiesta.Presentation.Web.Server/Modules/Core/Jobs/WeatherProfilingStressJob.cs) contributes `weather:profiling-stress` beneath the scheduler's `job:core_profiling_stress` operation and records `Cpu`, `Allocate` and `Retain` segments alongside its Runtime measurement. Its operation detail relates Runtime observations by executing-process identity and timestamps. Runtime metrics describe the process, not CPU or memory attributed to that operation.

The workload deliberately generates CPU, allocation and GC pressure; dispatch it only when that load is intended. It is a manual example, not an automatic production job. Shared profiling contracts, defaults and provider configuration are documented in the [application-neutral profiling guide](../../docs/features-profiling.md).

## Testing

Integration tests in `WeatherFiesta.IntegrationTests` use:

- **Isolated SQL Server databases** — Docker-backed fixtures give each application factory its own database; the factory also supports an InMemory fallback
- **No mocks for internal logic** — real handlers, ActiveEntity, and IRequester pipeline execute
- **Only external HTTP services mocked** — `IWeatherAgent` and `IWeatherGeocodingClient` via NSubstitute
- **Test authentication** — `TestAuthenticationHandler` returns a fully authenticated user with `CoreAdmin` role
- **Seeded test data** — `TestData.SeedAsync` populates the isolated database

[ProfilingEndpointsTests.cs](WeatherFiesta.IntegrationTests/Modules/Core/Presentation/ProfilingEndpointsTests.cs) verifies the separate API Requests page and saved-token access, city/weather request profiles, the authorized Profiling Lab, bounded concurrent city reviews, repeated/nested segments, the shared HTTP adapter, job/orchestration/pipeline behaviors, default and enriched HTTP records, natural periodic persistence, the non-HTTP stress job and Runtime overlay, blacklist exclusion, independent broker handler capture and executing-node filters, disabled-host behavior, and authorization on all profiling views and internal reads. Its bounded workload and test authentication are fixture-only; the application retains its normal authentication configuration.

```bash
# Run integration tests
dotnet test examples/WeatherFiesta/WeatherFiesta.IntegrationTests
```

## Project Structure

```
WeatherFiesta/
├── WeatherFiesta.Domain/
│   └── Modules/
│       └── Core/
│           ├── Events/
│           │   └── CityCreatedDomainEvent.cs
│           ├── Model/
│           │   ├── City.cs
│           │   ├── CurrentWeather.cs
│           │   ├── Enumerations.cs
│           │   ├── HourlyForecast.cs
│           │   ├── Location.cs
│           │   ├── UserCity.cs
│           │   ├── UserProfile.cs
│           │   ├── UserSubscription.cs
│           │   ├── WeatherAlert.cs
│           │   ├── WeatherForecast.cs
│           │   └── WeatherRecommendation.cs
│           ├── Rules/
│           │   └── WeatherRuleEngine.cs
│           └── Specifications/
│               ├── CitySpecifications.cs
│               └── UserSubscriptionSpecifications.cs
├── WeatherFiesta.Application/
│   └── Modules/
│       └── Core/
│           ├── Abstractions/
│           │   ├── IWeatherAgent.cs
│           │   └── IWeatherGeocodingClient.cs
│           ├── Commands/
│           │   ├── AdminCityCreateCommand.cs
│           │   ├── AdminCityDeleteCommand.cs
│           │   ├── AdminCityIngestCommand.cs
│           │   ├── AdminCityUpdateCommand.cs
│           │   ├── AdminCityWeatherResetCommand.cs
│           │   ├── AdminUserSubscriptionUpdateCommand.cs
│           │   ├── CityCreateCommand.cs
│           │   ├── CityIngestCommand.cs
│           │   ├── CityUnsubscribeCommand.cs
│           │   ├── ReorderCitiesCommand.cs
│           │   ├── SetPrimaryCityCommand.cs
│           │   ├── UserDeleteCommand.cs
│           │   ├── UserPreferencesUpdateCommand.cs
│           │   └── UserProfileUpdateCommand.cs
│           ├── Messages/
│           │   ├── WeatherActivityMessage.cs
│           │   └── WeatherActivityMessageHandler.cs
│           ├── Models/
│           │   ├── AdminCityCreateModel.cs
│           │   ├── AdminCityModel.cs
│           │   ├── AdminCitySubscriptionModel.cs
│           │   ├── AdminCityUpdateModel.cs
│           │   ├── CityModel.cs
│           │   ├── CitySuggestionModel.cs
│           │   ├── CurrentWeatherModel.cs
│           │   ├── DashboardModel.cs
│           │   ├── HourlyForecastModel.cs
│           │   ├── UnitPreferencesModel.cs
│           │   ├── UserCityModel.cs
│           │   ├── UserProfileModel.cs
│           │   ├── UserSubscriptionModel.cs
│           │   ├── WeatherAlertModel.cs
│           │   ├── WeatherForecastModel.cs
│           │   └── WeatherRecommendationModel.cs
│           ├── Queries/
│           │   ├── AdminCitiesQuery.cs
│           │   ├── AdminCitySubscriptionsQuery.cs
│           │   ├── AdminUserSubscriptionQuery.cs
│           │   ├── AdminUserSubscriptionsQuery.cs
│           │   ├── CityAlertsQuery.cs
│           │   ├── CityCompareQuery.cs
│           │   ├── CityExportQuery.cs
│           │   ├── CityRecommendationsQuery.cs
│           │   ├── CitySuggestionQuery.cs
│           │   ├── CitySunQuery.cs
│           │   ├── CityWeatherExportQuery.cs
│           │   ├── CityWeatherQuery.cs
│           │   ├── DashboardQuery.cs
│           │   ├── UserCitiesQuery.cs
│           │   ├── UserPreferencesQuery.cs
│           │   ├── UserProfileQuery.cs
│           │   └── UserSubscriptionQuery.cs
│           ├── Jobs/
│           │   ├── WeatherCleanupJob.cs
│           │   └── WeatherIngestionJob.cs
│           └── Tasks/
│               └── CoreSeederTask.cs
├── WeatherFiesta.Infrastructure/
│   └── Modules/
│       └── Core/
│           ├── EntityFramework/
│           │   ├── Configurations/
│           │   │   ├── CityEntityTypeConfiguration.cs
│           │   │   ├── CurrentWeatherEntityTypeConfiguration.cs
│           │   │   ├── UserCityEntityTypeConfiguration.cs
│           │   │   ├── UserProfileEntityTypeConfiguration.cs
│           │   │   ├── UserSubscriptionEntityTypeConfiguration.cs
│           │   │   └── WeatherForecastEntityTypeConfiguration.cs
│           │   ├── CoreDbContext.cs
│           │   └── CoreDbContextFactory.cs
│           └── OpenMeteo/
│               ├── GeocodingResult.cs
│               ├── IOpenMeteoClient.cs
│               ├── OpenMeteoClient.cs
│               ├── OpenMeteoWeatherAgent.cs
│               ├── WeatherData.cs
│               └── WeatherGeocodingClientAdapter.cs
├── WeatherFiesta.Presentation.Web.Server/
│   ├── Modules/
│   │   └── Core/
│   │       ├── CoreModule.cs
│   │       ├── CoreModuleMapperRegister.cs
│   │       └── Endpoints/
│   │           ├── CoreAdminEndpoints.cs
│   │           ├── CoreCityEndpoints.cs
│   │           ├── CoreDashboardEndpoints.cs
│   │           ├── CoreSubscriptionEndpoints.cs
│   │           ├── CoreUserEndpoints.cs
│   │           └── CoreWeatherEndpoints.cs
│   ├── Program.cs
│   └── ProgramExtensions.cs
└── WeatherFiesta.IntegrationTests/
    ├── ApplicationCommandTests.cs
    ├── ApplicationQueryTests.cs
    ├── CoreAdminEndpointsTests.cs
    ├── CoreCityEndpointsTests.cs
    ├── CoreDashboardEndpointsTests.cs
    ├── CoreSubscriptionEndpointsTests.cs
    ├── CoreUserEndpointsTests.cs
    ├── CoreWeatherEndpointsTests.cs
    ├── WeatherFiestaApplicationFactory.cs
    └── TestData.cs
```
## Node-aware metrics

The host uses `AddNodeIdentity(configuration.GetSection("NodeIdentity"))` and `AddMetrics(...WithEntityFramework<CoreDbContext>().WithBroadcastingControls())`. The default node ID is the normalized machine name. Set `NodeIdentity:NodeId` only when a different stable logical identity is needed. A fresh process gets a new RunId automatically, shared with Profiling.

The Metrics dashboard selects a logical node, one retained run, or All nodes. Every view includes shared storage resources once. Publication is asynchronous, so expect up to the flush interval plus query-cache and page-refresh lag. Default flushing is ten seconds; retention is seven days. Storage usage collection defaults to 30 seconds with a ten-second timeout.

Dashboard pause/resume uses the configured Broadcasting application scopes and active process registrations. Code switches stay local. A global resume does not lift a local disable or scope. New processes use startup settings. Clear always covers the entire application metrics store, independently of selection.

The node-aware metrics schema is incompatible with the earlier singleton state row. Use a fresh metrics schema through the context annotations or the adjacent `MetricsStorage.sql`. The script rejects the older record layout. Replace obsolete metrics tables only through an explicit operator action. No application-data migration, automatic database deletion, or metrics conversion is performed by this feature.
