// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

using System.Text.Json;
using BridgingIT.DevKit.Application.Auditing;
using BridgingIT.DevKit.Presentation.Web.Auditing;
using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Presentation.Web.Notifications;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Application.Utilities;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Examples.DoFiesta.Infrastructure;
using BridgingIT.DevKit.Examples.DoFiesta.Presentation.Web.Client.Layout;
using BridgingIT.DevKit.Examples.DoFiesta.Presentation.Web.Server;
using BridgingIT.DevKit.Examples.DoFiesta.Presentation.Web.Server.Components;
using BridgingIT.DevKit.Examples.DoFiesta.Presentation.Web.Server.Modules.Core;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MudBlazor.Services;
using Scalar.AspNetCore;

// ===============================================================================================
// Create the webhost
var builder = DevKitWebApplication.CreateBuilder(args)
    .AddConfiguration()
    .AddLogging();

// ===============================================================================================
// Configure the modules
builder.Services.AddModules(builder.Configuration, builder.Environment)
    .WithModule<CoreModule>();

// ===============================================================================================
// Configure the services
builder.Services.AddAuditing(options => options.Application("DoFiesta"))
    .WithEntityFrameworkProvider<CoreDbContext>(options => options
        .StartupDelay(TimeSpan.FromSeconds(2))
        .Configure(settings => settings with { Buffered = builder.Configuration.GetValue("Auditing:Buffered", true) }))
    .WithExposure(new AuditExposureOptions { ExposeChangeValues = true })
    .WithExportFormatter(_ => new CefAuditExportFormatter(new() { Vendor = "BridgingIT", Product = "DoFiesta", Version = "1" }))
    .WithHttpRequests(options => options.IncludeAuditIdHeader = true)
    .AddConsoleCommands();

builder.Services.AddRequester()
    .AddHandlers()
    .WithAuditing()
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
    .WithBehavior(typeof(MetricsNotificationBehavior<,>))
    .WithBehavior(typeof(MetricsNotificationHandlerBehavior<,>))
    .WithBehavior(typeof(TracingBehavior<,>))
    .WithBehavior(typeof(ModuleScopeBehavior<,>))
    .WithBehavior(typeof(DatabaseTransactionPipelineBehavior<,>))
    .WithBehavior(typeof(ValidationPipelineBehavior<,>))
    .WithBehavior(typeof(RetryPipelineBehavior<,>))
    .WithBehavior(typeof(TimeoutPipelineBehavior<,>));

builder.Services.AddMessaging(builder.Configuration, o => o
        .StartupDelay("00:00:10"))
    .WithAuditing(producing: true, consuming: true)
    .WithBehavior<ModuleScopeMessagePublisherBehavior>()
    .WithBehavior<ModuleScopeMessageHandlerBehavior>()
    .WithBehavior<MetricsMessagePublisherBehavior>()
    .WithBehavior<MetricsMessageHandlerBehavior>()
    .WithBehavior<RetryMessageHandlerBehavior>()
    .WithBehavior<TimeoutMessageHandlerBehavior>()
    .WithEntityFrameworkBroker<CoreDbContext>()
    .AddMcpHandlers();

builder.Services.AddQueueing(builder.Configuration, o => o
        .StartupDelay("00:00:10"))
    .WithAuditing()
    .WithEntityFrameworkBroker<CoreDbContext>()
    .AddMcpHandlers();

const string notificationOperatorPolicy = "NotificationOperators";
builder.Services.AddNotifications(builder.Configuration, notifications => notifications
    .WithEntityFrameworkOutbox<CoreDbContext>(options =>
    {
        options.Immediate = true;
        options.Interval = TimeSpan.FromSeconds(5);
        options.BatchSize = 25;
        options.LeaseDuration = TimeSpan.FromMinutes(2);
        options.ArchiveAfter = TimeSpan.FromHours(1);
    })
    .AddEmail(email => email.WithFakeSmtpClientFallback())
    .AddEndpoints(notificationOperatorPolicy));

builder.Services.AddAuthorizationBuilder().AddPolicy(notificationOperatorPolicy,
    policy => policy.RequireAuthenticatedUser().RequireRole(Role.Administrators));

builder.Services.AddMapping().WithMapster();

// Register log services for the DevKit dashboard.
builder.Services.AddLogEntryServices<CoreDbContext>(o => o
        .Enabled(builder.Environment.IsDevelopment() || EnvironmentExtensions.IsBuildTimeOpenApiGeneration()));

// Startup Tasks ==============================
builder.Services.AddStartupTasks(o => o
        .Enabled().StartupDelay(builder.Configuration["StartupTasks:StartupDelay"]))
    .WithBehavior<AuditingStartupTaskBehavior>()
    //.WithTask<EchoStartupTask>(o => o.Enabled(builder.Environment.IsDevelopment()).StartupDelay("00:00:30"))
    .WithBehavior<ModuleScopeStartupTaskBehavior>();

// Configure Authentication ==============================
builder.Services.AddScoped<ICurrentUserAccessor, HttpCurrentUserAccessor>();
//builder.Services.AddFakeAuthentication(Fakes.Users, builder.Environment.IsDevelopment());
builder.Services
    .AddJwtBearerAuthentication(builder.Configuration)
    .AddCookieAuthentication();

// Identity Provider Middleware ==============================
builder.Services.AddFakeIdentityProvider(o => o // configures the internal oauth identity provider with its endpoints and signin page
    .Enabled(builder.Environment.IsDevelopment())
    //.WithIssuer("https://dev-app-bitdevkit-todos-e2etb4dgcubabsa4.westeurope-01.azurewebsites.net") // host should match Authority (appsettings.json:Authentication:Authority)
    .WithIssuer(builder.Configuration["Authentication:Authority"]) // a worktree instance replaces it with the slot origin
    .WithUsers(FakeUsers.Starwars)
    .WithTokenLifetimes(accessToken: TimeSpan.FromHours(48), refreshToken: TimeSpan.FromDays(14)) // default x2
    .WithClient( // optional client configuration
        "Blazor WASM Frontend",
        "blazor-wasm",
        "https://dev-app-bitdevkit-todos-e2etb4dgcubabsa4.westeurope-01.azurewebsites.net/authentication/login-callback", "https://dev-app-bitdevkit-todos-e2etb4dgcubabsa4.westeurope-01.azurewebsites.net/authentication/logout-callback",
        "/authentication/login-callback", "/authentication/logout-callback", // relative uris resolve against the issuer origin
        "/openapi/oauth2-redirect.html", "https://dev-app-bitdevkit-todos-e2etb4dgcubabsa4.westeurope-01.azurewebsites.net/openapi/oauth2-redirect.html") // swaggerui authorize
    .WithClient(
        "bdk dashboard",
        "dashboard",
        $"{builder.Configuration["Authentication:Authority"]}/_bdk/dashboard/signin-oidc")
    .WithClient("Scalar", "scalar", $"{builder.Configuration["Authentication:Authority"]}/scalar/")); // trailing slash is needed for login popup to close!?

builder.Services.AddEndpoints<SystemEndpoints>();
builder.Services.AddDashboard(o => o
    .Enabled()
    .Authorize(a => a
        .UseOpenIdConnect(builder.Configuration["Authentication:Authority"])
        .RequireRole(Role.Administrators))
    .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.EntityFramework.ChangeHistory.Dashboard.DashboardEndpoints>()
    .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Auditing.Dashboard.DashboardEndpoints>()
    .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Caching.Dashboard.DashboardEndpoints>());
builder.Services.AddEntitiesDashboard(o => o.EditRoles.Add(Role.Administrators));
builder.Services.AddBroadcasting(o => o.Enabled(builder.Environment.IsDevelopment()).StartupDelay("00:00:10").Scopes("default"))
    .WithEntityFrameworkRegistry<CoreDbContext>()
    .WithHttpTransport(o => o.SharedSecret(builder.Configuration["Broadcasting:SharedSecret"]));
// Logging, Metrics, and Profiling resolve this same identity when the host builds.
builder.Services.AddNodeIdentity(builder.Configuration.GetSection("NodeIdentity"));
MetricsServiceCollectionExtensions.AddMetrics(
    builder.Services, o => o
        .Enabled()
        .WithStorage(builder.Configuration.GetSection("Metrics:Storage"), storage =>
        {
            if (EnvironmentExtensions.IsBuildTimeOpenApiGeneration()) storage.Enabled(false);
        })
        .WithEntityFramework<CoreDbContext>()
        .WithBroadcastingControls());
builder.Services.AddAppOpenTelemetry(builder.Configuration, builder.Environment);

builder.Services.ConfigureJson();
builder.Services.Configure<ApiBehaviorOptions>(ConfiguraApiBehavior);
builder.Services.AddSingleton<IConfigurationRoot>(builder.Configuration);
builder.Services.AddHealthChecks();
builder.Services.AddHttpContextAccessor();

builder.Services.AddControllers(); // needed for openapi gen, even with no controllers
builder.Services.AddResponseProblemDetails(o =>
{
    o.IncludeExceptionDetails = builder.Environment.IsDevelopment();
});
// To use the standalone exception handler chain, replace the combined registration above.
//builder.Services.AddExceptionHandler(o =>
//{
//    // Configuration
//    o.IncludeExceptionDetails = builder.Environment.IsDevelopment();
//    o.EnableLogging = true;

//    // Custom handlers with priority and conditions
//    o.AddHandler<AuditExceptionHandler>(priority: 100)
//           .AddHandler<DebugExceptionHandler>(when: builder.Environment.IsDevelopment(), priority: 1000);

//    // Add EF Core handlers (incl. Concurrency)
//    o.AddEntityFrameworkHandlers();

//    // Fluent exception mapping
//    o.Map<EntityNotFoundException>(StatusCodes.Status404NotFound, "Entity Not Found")
//           .Map<AggregateNotFoundException>(StatusCodes.Status404NotFound, "AggregateNotFoundException Not Found")
//           .Map<ConflictException>(StatusCodes.Status409Conflict)
//           .Map<DomainException>((ex, ctx) => new ProblemDetails
//           {
//               Title = "Domain Error",
//               Status = StatusCodes.Status422UnprocessableEntity,
//               Extensions = { ["code"] = ex.Code }

//           });

//    // Exception filtering
//    o.Ignore<OperationCanceledException>()
//           .Rethrow<OutOfMemoryException>();

//    // Problem details enrichment
//    o.EnrichProblemDetails = (ctx, problem, ex) =>
//    {
//        problem.Extensions["correlationId"] = ctx.TraceIdentifier;
//        problem.Extensions["timestamp"] = DateTimeOffset.UtcNow;
//    };

//});
builder.Services.AddAppOpenApi();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveWebAssemblyComponents();

builder.Services.AddMudServices();
builder.Services.AddConsoleCommandsInteractive();

// ===============================================================================================
// Configure the HTTP request pipeline
var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();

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
}

app.UseRuleLogger();
app.UseResultLogger();

app.UseHttpsRedirection();
//app.UseExceptionHandler();

app.UseStaticFiles();
app.UseRequestCorrelation();
app.UseRequestModuleContext();
app.UseRequestLogging();
app.UseRequestMetrics();

app.UseRouting();
app.UseCors();
app.UseAntiforgery();

app.UseModules();

//app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuditing();
app.UseResponseProblemDetails();
app.UseAuthorization();

app.UseCurrentUserLogging();

app.MapModules();
app.MapControllers();
app.MapEndpoints();

app.MapStaticAssets(); // needed for dotnet10 Blazor WASM static assets
app.MapRazorComponents<App>()
    .AddInteractiveWebAssemblyRenderMode()
    //.AddInteractiveServerRenderMode()
    .AddAdditionalAssemblies(typeof(MainLayout).Assembly);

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

static void ConfiguraApiBehavior(ApiBehaviorOptions options)
{
    options.SuppressModelStateInvalidFilter = true;
}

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

//void ConfigureOpenApiDocument(AspNetCoreOpenApiDocumentGeneratorSettings settings)
//{
//    settings.DocumentName = "v1";
//    settings.Version = "v1";
//    settings.Title = "Backend API";
//}

public partial class Program
{
    // this partial class is needed to set the accessibilty for the Program class to public
    // needed for testing with a test fixture https://learn.microsoft.com/en-us/aspnet/core/test/integration-tests?view=aspnetcore-7.0#basic-tests-with-the-default-webapplicationfactory
}
