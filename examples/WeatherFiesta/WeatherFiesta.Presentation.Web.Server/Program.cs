// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

using System.Text.Json;
using BridgingIT.DevKit.Application.Auditing;
using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Application.Orchestrations;
using BridgingIT.DevKit.Application.Queueing;
using BridgingIT.DevKit.Application.Storage;
using BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure;
using BridgingIT.DevKit.Infrastructure.Notifications;

// ===============================================================================================
// Create the app host
var builder = DevKitWebApplication.CreateBuilder(args)
    .AddConfiguration()
    .AddLogging()
    .AddModules(c => c
        .WithModule<CoreModule>()
        .WithModule<SubscriptionsModule>())
    .AddMcp(c => c
        .WithHandler<CoreModuleMcpHandler>());

// ===============================================================================================
// Configure the app services
builder.Services.AddAuditing(options => options.Application("WeatherFiesta"))
    .WithEntityFrameworkProvider<CoreDbContext>(options => options
        .StartupDelay(TimeSpan.FromSeconds(2))
        .Configure(settings => settings with { Buffered = builder.Configuration.GetValue("Auditing:Buffered", true) }))
    .WithExposure(new AuditExposureOptions { ExposeChangeValues = true })
    .WithExportFormatter(_ => new CefAuditExportFormatter(new() { Vendor = "BridgingIT", Product = "WeatherFiesta", Version = "1" }))
    .WithHttpRequests(options => options.IncludeAuditIdHeader = true)
    .AddConsoleCommands();

builder.Services.AddRequester()
    .AddHandlers()
    .WithAuditing()
    .WithBehavior(typeof(ProfilingRequestBehavior<,>))
    .WithBehavior(typeof(MetricsRequestBehavior<,>))
    .WithBehavior(typeof(TracingBehavior<,>))
    .WithBehavior(typeof(ModuleScopeBehavior<,>))
    .WithBehavior(typeof(DatabaseTransactionPipelineBehavior<,>))
    .WithBehavior(typeof(ValidationPipelineBehavior<,>))
    .WithBehavior(typeof(RetryPipelineBehavior<,>))
    .WithBehavior(typeof(TimeoutPipelineBehavior<,>));

builder.Services.AddNotifier()
    .AddHandlers()
    .WithAuditing()
    .WithBehavior(typeof(ProfilingNotificationBehavior<,>))
    .WithBehavior(typeof(ProfilingNotificationHandlerBehavior<,>))
    .WithBehavior(typeof(MetricsNotificationBehavior<,>))
    .WithBehavior(typeof(MetricsNotificationHandlerBehavior<,>))
    .WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior<,>))
    .WithBehavior(typeof(TracingBehavior<,>))
    .WithBehavior(typeof(ModuleScopeBehavior<,>))
    .WithBehavior(typeof(DatabaseTransactionPipelineBehavior<,>))
    .WithBehavior(typeof(ValidationPipelineBehavior<,>))
    .WithBehavior(typeof(RetryPipelineBehavior<,>))
    .WithBehavior(typeof(TimeoutPipelineBehavior<,>));

builder.Services.AddMessaging(builder.Configuration, o => o
        .StartupDelay("00:00:30"))
    .WithAuditing(producing: true, consuming: true)
    .WithBehavior<MessageHandlerProfilingBehavior>()
    .WithBehavior<ModuleScopeMessagePublisherBehavior>()
    .WithBehavior<ModuleScopeMessageHandlerBehavior>()
    .WithBehavior<MetricsMessagePublisherBehavior>()
    .WithBehavior<MetricsMessageHandlerBehavior>()
    .WithBehavior<RetryMessageHandlerBehavior>()
    .WithBehavior<TimeoutMessageHandlerBehavior>()
    .WithSubscription<WeatherHelloWorldMessage, WeatherHelloWorldMessageHandler>()
    .WithEntityFrameworkBroker<CoreDbContext>()
    .AddEndpoints();

builder.Services.AddQueueing(builder.Configuration, o => o
        .StartupDelay("00:00:30"))
    .WithAuditing()
    .WithBehavior<QueueHandlerProfilingBehavior>()
    .WithBehavior<ModuleScopeQueueEnqueuerBehavior>()
    .WithBehavior<ModuleScopeQueueHandlerBehavior>()
    .WithBehavior<MetricsQueueEnqueuerBehavior>()
    .WithBehavior<MetricsQueueHandlerBehavior>()
    .WithSubscription<WeatherHelloWorldQueueMessage, WeatherHelloWorldQueueMessageHandler>()
    .WithSubscription<OpenMeteoWeatherArchiveMessage, OpenMeteoWeatherArchiveHandler>()
    .WithSubscription<WeatherReportGenerationMessage, WeatherReportGenerationHandler>()
    .WithEntityFrameworkBroker<CoreDbContext>()
    .AddEndpoints();

builder.Services.AddNotifications(builder.Configuration, o => o
    .Enabled()
    .WithEntityFrameworkOutbox<CoreDbContext>(options =>
    {
        options.Immediate = true;
        options.StartupDelay = TimeSpan.FromSeconds(10);
    })
    .WithAuditing()
    .AddEmail(e => e.WithFakeSmtpClientFallback("weatherfiesta@example.com", "WeatherFiesta")));

builder.Services.AddOrchestrations(o => o
        .Enabled()
        .StartupDelay("00:00:30"))
    // .WithOrchestration<TodoItemLifecycleOrchestration>()
    .WithBehavior<MetricsOrchestrationBehavior>()
    .WithEntityFramework<CoreDbContext>()
    .AddEndpoints();

builder.Services.AddBroadcasting(o => o
        .Enabled(builder.Environment.IsDevelopment())
        .StartupDelay("00:00:10")
        .Scopes("default"))
    .WithEntityFrameworkRegistry<CoreDbContext>()
    .WithHttpTransport(o => o
        .SharedSecretFromConfiguration(builder.Configuration))
    .AddConsoleCommands();

builder.Services.AddStoragePermalinks()
    .UseEntityFramework<CoreDbContext>()
    .AddDownloadEndpoints();

builder.Services.AddFileStorage(factory => factory
        .RegisterProvider("documents", storage => storage
            .UseEntityFramework<CoreDbContext>(
                "documents",
                "Entity Framework backed operational file storage",
                options => options
                    .PageSize(200)
                    .MaximumBufferedContentSize(8 * 1024 * 1024))
            .WithMetrics()
            .WithAuditing()
            .WithPermalinks()
            .WithProfiling()
            .WithLifetime(ServiceLifetime.Singleton))
        .RegisterProvider("attachments", storage => storage
            .UseEntityFramework<CoreDbContext>(
                "attachments",
                "Entity Framework backed attachment and import file storage",
                options => options
                    .PageSize(200)
                    .MaximumBufferedContentSize(8 * 1024 * 1024))
            .WithMetrics()
            .WithAuditing()
            .WithPermalinks()
            .WithProfiling()
            .WithLifetime(ServiceLifetime.Singleton)))
        .AddEndpoints(options => options.RequireAuthorization())
        .AddConsoleCommands();

builder.Services.AddDocumentStorage(o => o.Enabled())
    .WithProfilingBehavior<OpenMeteoWeatherArchiveDocument>()
    .WithBehavior<LoggingDocumentStoreClientBehavior<OpenMeteoWeatherArchiveDocument>>()
    .WithMetricsBehavior<OpenMeteoWeatherArchiveDocument>()
    .WithEntityFrameworkClient<OpenMeteoWeatherArchiveDocument, CoreDbContext>(
        documentStoreOptions: new DocumentStoreOptions
        {
            AllowFullScans = true
        })
    .WithAuditing<OpenMeteoWeatherArchiveDocument>()
    .WithPermalinks<OpenMeteoWeatherArchiveDocument>()
    .AddMaintenanceEndpoints(options => options.RequireAuthorization(), enabled: true)
    .AddReadEndpoints(options => options.RequireAuthorization(), enabled: true)
    .AddConsoleCommands();

builder.Services.AddBlobStorage(o => o.Enabled())
    .WithAuditing()
    .WithProfilingBehavior()
    .WithLoggingBehavior()
    .WithMetricsBehavior()
    .WithTracingBehavior()
    .WithEntityFrameworkClient<CoreDbContext>(o =>
    {
        o.AllowFullScans = true;
        o.DefaultTake = 50;
        o.MaxTake = 250;
    })
    .WithPermalinks()
    .AddMaintenanceEndpoints(options => options.RequireAuthorization(), enabled: true)
    .AddReadEndpoints(options => options.RequireAuthorization(), enabled: true)
    .AddConsoleCommands();

builder.Services.AddMapping().WithMapster();

// ===============================================================================================
// Configure Authentication
builder.Services.AddScoped<ICurrentUserAccessor, HttpCurrentUserAccessor>();
builder.Services
    .AddJwtBearerAuthentication(builder.Configuration);

// Identity Provider ==============================================================================
builder.Services.AddFakeIdentityProvider(o => o
    .Enabled(builder.Environment.IsDevelopment())
    .WithIssuer(builder.Configuration["Authentication:Authority"])
    .WithUsers(FakeUsers.Starwars)
    .WithTokenLifetimes(accessToken: TimeSpan.FromHours(48), refreshToken: TimeSpan.FromDays(14))
    .WithClient(
        "WeatherFiesta API",
        "weatherfiesta-api",
        "/authentication/login-callback",
        "/authentication/logout-callback",
        "/openapi/oauth2-redirect.html")
    .WithClient(
        "bdk dashboard",
        "dashboard",
        $"{builder.Configuration["Authentication:Authority"]}/_bdk/dashboard/signin-oidc")
    .WithClient("Scalar", "scalar", $"{builder.Configuration["Authentication:Authority"]}/scalar/"));

builder.Services.AddEndpoints<SystemEndpoints>();
builder.Services.AddProfiling(o => o
        .Enabled(builder.Environment.IsDevelopment()))
    .WithRuntimeProfiling()
    .WithOperationProfiling()
    .WithRequestProfiling(o => o.StripPathPrefix("/api"))
    .AddConsoleCommands(builder.Environment.IsDevelopment());
builder.Services.AddDashboard(o => o
    .Enabled(builder.Environment.IsDevelopment())
    .Authorize(o => o
        .UseOpenIdConnect(builder.Configuration["Authentication:Authority"])
        .RequireRole(Role.Administrators))
    .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Auditing.Dashboard.DashboardEndpoints>());
// .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Jobs.Dashboard.DashboardEndpoints>()
// .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Messaging.Dashboard.DashboardEndpoints>()
// .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Queueing.Dashboard.DashboardEndpoints>()
// .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Orchestrations.Dashboard.DashboardEndpoints>()
// .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Storage.Files.Dashboard.DashboardEndpoints>());
builder.Services.AddEntitiesDashboard(options =>
{
    options.EditRoles.Add(Role.Administrators);
    options.ConfigureCoreEntities();
    SubscriptionsModule.ConfigureEntities(options);
});

// ===============================================================================================
// Register log services and endpoints
builder.Services.AddLogEntryServices<CoreDbContext>(o => o
    .Enabled(builder.Environment.IsDevelopment() || EnvironmentExtensions.IsBuildTimeOpenApiGeneration()));
    //.AddEndpoints(builder.Environment.IsDevelopment() || EnvironmentExtensions.IsBuildTimeOpenApiGeneration());

// ===============================================================================================
// Configure Metrics and Telemetry
// Logging, Metrics, and Profiling resolve this same identity when the host builds.
builder.Services.AddNodeIdentity(builder.Configuration.GetSection("NodeIdentity"));
builder.Services.AddMetrics(o => o
        .Enabled()
        .AddEndpoints()
        .WithStorage(builder.Configuration.GetSection("Metrics:Storage"), storage =>
        {
            if (EnvironmentExtensions.IsBuildTimeOpenApiGeneration()) storage.Enabled(false);
        })
        .WithEntityFramework<CoreDbContext>()
        .WithBroadcastingControls());
builder.Services.AddAppOpenTelemetry(builder.Configuration, builder.Environment);

builder.Services.ConfigureJson();
builder.Services.Configure<ApiBehaviorOptions>(options => options.SuppressModelStateInvalidFilter = true);
builder.Services.AddSingleton<IConfigurationRoot>(builder.Configuration);
builder.Services.AddHealthChecks();
builder.Services.AddConsoleCommandsInteractive();
builder.Services.AddHttpContextAccessor();
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader().WithExposedHeaders("X-Ndjson-Mode", "X-Ndjson-Envelope-Version")));
builder.Services.AddNdjsonStreaming();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Concat([NdjsonDefaults.CONTENT_TYPE]);
});

builder.Services.AddControllers(); // needed for openapi gen, even with no controllers

builder.Services.AddResponseProblemDetails(o =>
{
    o.IncludeExceptionDetails = builder.Environment.IsDevelopment();
});

builder.Services.AddAppOpenApi();

// ===============================================================================================
// Configure the HTTP request pipeline
var app = builder.Build();

app.UseRequestCorrelation();
app.UseRequestProfiling();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(o =>
    {
        o.OpenApiRoutePattern = "/openapi.json";
        o.WithTitle("Web API")
         .WithDefaultHttpClient(ScalarTarget.CSharp, ScalarClient.HttpClient)
         .AddPreferredSecuritySchemes(JwtBearerDefaults.AuthenticationScheme)
         .AddAuthorizationCodeFlow(JwtBearerDefaults.AuthenticationScheme, flow =>
         {
             var idpOptions = app.Services.GetService<FakeIdentityProviderEndpointsOptions>();
             var idpClient = idpOptions?.Clients?.FirstOrDefault(c => c.Name.SafeEquals("Scalar"));
             flow.ClientId = idpClient?.ClientId;
             flow.AuthorizationUrl = $"{idpOptions?.Issuer}/_bdk/api/identity/connect/authorize";
             flow.TokenUrl = $"{idpOptions?.Issuer}/_bdk/api/identity/connect/token";
             flow.RedirectUri = idpClient?.RedirectUris?.FirstOrDefault();
         });
    });
}
else
{
    app.UseExceptionHandler("/Error", true);
    app.UseHsts();
    app.Map("/Error", () => TypedResults.Content(
            "<!doctype html><html lang=\"en\"><title>Server error</title><h1>An error occurred while processing your request.</h1></html>",
            "text/html; charset=utf-8",
            statusCode: StatusCodes.Status500InternalServerError))
        .AllowAnonymous()
        .ExcludeFromDescription();
}

app.UseRuleLogger();
app.UseResultLogger();

app.UseHttpsRedirection();
app.UseRequestProfilingExceptionObserver();
app.UseRouting();
// This app previously had no response compression. Keep ordinary responses unchanged.
app.UseWhen(context => context.GetEndpoint()?.Metadata.GetMetadata<NdjsonEndpointDescriptor>() is not null,
    branch => branch.UseNdjsonResponseCompression());
//app.UseExceptionHandler();

app.UseStaticFiles();
app.UseRequestModuleContext();
app.UseRequestLogging();
app.UseRequestMetrics();

app.UseCors();
//app.UseAntiforgery();

app.UseModules();
app.UseActiveEntity(app.Services);

app.UseAuthentication();
// Let the test email action capture admission through Notifications despite the HTTP audit dashboard exclusion.
app.UseWhen(context => context.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName
    != "_bdk.Dashboard.Notifications.Alive", branch => branch.UseAuditing());
app.UseResponseProblemDetails();
app.UseAuthorization();

app.UseCurrentUserLogging();

app.MapModules();
app.MapControllers();
app.MapEndpoints();

app.MapHealthChecks("/healthz", new HealthCheckOptions
{
    ResponseWriter = WriteHealthCheckResponse
});
app.MapHealthChecks("/readyz", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("ready"),
    ResponseWriter = WriteHealthCheckResponse
});

app.UseConsoleCommandsInteractiveStats();
app.UseConsoleCommandsInteractive();

app.Run();

static Task WriteHealthCheckResponse(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json; charset=utf-8";

    var payload = new
    {
        status = report.Status.ToString(),
        totalDuration = report.TotalDuration,
        entries = report.Entries.ToDictionary(
            entry => entry.Key,
            entry => new
            {
                status = entry.Value.Status.ToString(),
                description = entry.Value.Description,
                duration = entry.Value.Duration,
                exception = entry.Value.Exception?.Message,
                data = entry.Value.Data.ToDictionary(data => data.Key, data => data.Value)
            })
    };

    return context.Response.WriteAsync(JsonSerializer.Serialize(payload, new JsonSerializerOptions
    {
        WriteIndented = true
    }));
}

public partial class Program;
