// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests;

using BridgingIT.DevKit.Examples.WeatherFiesta.Presentation.Web.Server.Modules.Core;
using BridgingIT.DevKit.Application.Caching;
using BridgingIT.DevKit.Application.Notifications;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;

/// <summary>
/// Custom WebApplicationFactory for WeatherFiesta integration tests.
/// Uses a test EF Core database so real handlers, ActiveEntity, and IRequester pipeline
/// run against isolated data. Only external HTTP services are mocked.
/// </summary>
/// <example><code>using var client = factory.CreateClient();</code></example>
public class WeatherFiestaApplicationFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string dbName = $"WeatherFiestaTestDb_{Guid.NewGuid():N}";
    private readonly MsSqlContainer sqlContainer;
    private string sqlServerConnectionString;
    private bool seeded;
    private ITestOutputHelper output;

    public WeatherFiestaApplicationFactory()
    {
        this.sqlContainer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    }

    internal WeatherFiestaApplicationFactory(string sqlServerConnectionString)
    {
        this.sqlServerConnectionString = sqlServerConnectionString;
    }

    /// <summary>Gets the mocked weather agent (external HTTP service).</summary>
    public IWeatherAgent WeatherAgent { get; } = Substitute.For<IWeatherAgent>();

    /// <summary>Gets the mocked geocoding client (external HTTP service).</summary>
    public IWeatherGeocodingClient GeocodingClient { get; } = Substitute.For<IWeatherGeocodingClient>();

    /// <summary>Gets the fake current user accessor.</summary>
    public ICurrentUserAccessor CurrentUserAccessor { get; private set; }

    /// <summary>
    /// Sets the xUnit test output helper for logging integration test output.
    /// Must be called before any service resolution or client creation.
    /// </summary>
    public void SetOutput(ITestOutputHelper output)
    {
        this.output = output;
    }

    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        if (this.sqlContainer is not null)
        {
            await this.sqlContainer.StartAsync();
            this.sqlServerConnectionString = new SqlConnectionStringBuilder(this.sqlContainer.GetConnectionString())
            {
                InitialCatalog = $"WeatherFiesta_{Guid.NewGuid():N}"
            }.ConnectionString;
        }

        await this.SeedAsync();
    }

    /// <inheritdoc/>
    public new async Task DisposeAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(this.sqlServerConnectionString))
            {
                using var scope = this.Services.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
                this.RequireOwnedTarget(dbContext);
                await dbContext.Database.EnsureDeletedAsync();
            }
        }
        finally
        {
            await base.DisposeAsync();
            if (this.sqlContainer is not null)
            {
                await this.sqlContainer.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Seeds the test database with test data (idempotent per factory instance).
    /// </summary>
    public async Task SeedAsync()
    {
        if (this.seeded)
        {
            return;
        }

        using var scope = this.Services.CreateScope();
        ActiveEntityConfigurator.SetGlobalServiceProvider(this.Services);
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        this.RequireOwnedTarget(dbContext);
        if (!string.IsNullOrWhiteSpace(this.sqlServerConnectionString))
        {
            using var cached = this.Services.GetRequiredService<IDbContextFactory<CoreDbContext>>().CreateDbContext();
            this.RequireOwnedTarget(cached);
        }

        await dbContext.Database.EnsureCreatedAsync();
        this.Services.GetService<IDatabaseReadyService>()?.SetReady(nameof(CoreDbContext));
        await TestData.SeedAsync(dbContext);
        this.seeded = true;
    }

    /// <summary>
    /// Resets the test database by deleting and recreating it.
    /// Each factory has a unique DB name so this only affects this instance.
    /// </summary>
    public async Task ResetDatabaseAsync()
    {
        using var scope = this.Services.CreateScope();
        ActiveEntityConfigurator.SetGlobalServiceProvider(this.Services);
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        this.RequireOwnedTarget(dbContext);
        await dbContext.Database.EnsureDeletedAsync();
        await dbContext.Database.EnsureCreatedAsync();
        await TestData.SeedAsync(dbContext);
        var cleared = await this.Services.GetRequiredService<IApplicationCache>()
            .GetCollection<CitySuggestionModel[]>(CitySuggestionService.CollectionName).ClearAsync();
        if (cleared.IsFailure) { throw new InvalidOperationException("The test geocoding collection did not clear."); }

        this.seeded = true;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) => configuration
            // Ordinary fixture tests recreate the business schema in one long-lived host.
            // Dedicated cache tests create fresh SQL-backed child hosts after each reset.
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Caching:Application:Providers:core:Kind"] = "InMemory",
                ["Caching:Application:Collections:city-suggestions:Loading:CoordinationScope"] = "NodeLocal",
                ["Notifications:Email:Smtp:Host"] = string.Empty
            }));

        builder.ConfigureServices(services =>
        {
            var outboxPolicy = (NotificationOutboxPolicy)services
                .Single(descriptor => descriptor.ServiceType == typeof(NotificationOutboxPolicy)).ImplementationInstance;
            outboxPolicy.StartupDelay = TimeSpan.Zero;

            // Remove DbContext registrations from the application host.
            // Remove by index (backwards) because ServiceDescriptor.Equals checks
            // factory delegates, making Remove(descriptor) fail for factory-registered services.
            for (var i = services.Count - 1; i >= 0; i--)
            {
                var st = services[i].ServiceType;
                var it = services[i].ImplementationType;
                var useInMemory = string.IsNullOrWhiteSpace(this.sqlServerConnectionString);
                var isSqlServerProviderRegistration = it?.Assembly?.GetName().Name == "Microsoft.EntityFrameworkCore.SqlServer" ||
                    (st.IsGenericType && st.GenericTypeArguments.Any(
                        t => t?.Assembly?.GetName().Name == "Microsoft.EntityFrameworkCore.SqlServer"));

                if (st == typeof(DbContextOptions<CoreDbContext>) ||
                    st == typeof(DbContextOptions) ||
                    st == typeof(CoreDbContext) ||
                    st == typeof(IDbContextResolver) ||
                    (!string.IsNullOrWhiteSpace(this.sqlServerConnectionString) && it == typeof(DbContextResolver)) ||
                    (useInMemory && isSqlServerProviderRegistration))
                {
                    services.RemoveAt(i);
                }
            }

            // Remove ALL hosted services. In integration tests we don't need
            // DatabaseCreatorService, OutboxDomainEventService, or StartupTasks.
            // These are registered via factory delegates (ImplementationType is null),
            // so we cannot filter by type name — just remove all IHostedService registrations.
            for (var i = services.Count - 1; i >= 0; i--)
            {
                if (services[i].ServiceType == typeof(IHostedService))
                {
                    services.RemoveAt(i);
                }
            }

            // Remove startup task definitions (seeders)
            for (var i = services.Count - 1; i >= 0; i--)
            {
                var d = services[i];
                if (d.ImplementationType?.Name?.Contains("Seeder") == true ||
                    d.ImplementationType?.Name?.Contains("StartupTaskDefinition") == true ||
                    d.ServiceType?.Name?.Contains("StartupTaskDefinition") == true)
                {
                    services.RemoveAt(i);
                }
            }

            if (string.IsNullOrWhiteSpace(this.sqlServerConnectionString))
            {
                // Register InMemory DbContext with a unique DB name per factory instance.
                // Using manual registration (singleton options + scoped context) instead of
                // AddDbContext to avoid EF Core's IDatabaseProvider singleton conflict.
                // AddDbContext registers provider services that clash when SqlServer was registered first.
                var inMemoryOptions = new DbContextOptionsBuilder<CoreDbContext>()
                    .UseInMemoryDatabase(this.dbName).Options;
                services.AddSingleton(inMemoryOptions);
                services.AddScoped<CoreDbContext>();
            }
            else
            {
                services.AddDbContext<CoreDbContext>(options => options.UseSqlServer(this.sqlServerConnectionString));
                services.Replace(ServiceDescriptor.Singleton<IDbContextFactory<CoreDbContext>>(provider => new SqlServerDbContextFactory<CoreDbContext>(provider,
                    new DbContextOptionsBuilder<CoreDbContext>().UseSqlServer(this.sqlServerConnectionString).Options)));
            }

            // Register IDbContextResolver (needed by DatabaseTransactionPipelineBehavior).
            // AddSqlServerDbContext normally registers this, but we removed SqlServer.
            services.AddScoped<IDbContextResolver, DbContextResolver>();
            // These test hosts omit background workers; use confirmed inline delivery.
            services.Replace(ServiceDescriptor.Singleton<BridgingIT.DevKit.Application.Auditing.IAuditingStorageProvider>(provider =>
                new BridgingIT.DevKit.Infrastructure.EntityFramework.Auditing.EntityFrameworkAuditStorageProvider<CoreDbContext>(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    provider.GetRequiredService<BridgingIT.DevKit.Infrastructure.EntityFramework.Auditing.AuditEntityFrameworkOptions>() with { Buffered = false },
                    provider.GetRequiredService<BridgingIT.DevKit.Application.Auditing.AuditingOptions>(),
                    provider.GetRequiredService<BridgingIT.DevKit.Application.Auditing.AuditFieldCatalog>(),
                    provider.GetRequiredService<BridgingIT.DevKit.Application.Auditing.AuditIntegrityReadPolicy>(),
                    provider.GetRequiredService<BridgingIT.DevKit.Application.Auditing.AuditRetentionOptions>(),
                    provider.GetRequiredService<TimeProvider>())));

            if (!string.IsNullOrWhiteSpace(this.sqlServerConnectionString))
            {
                RemoveActiveEntityRegistrations(services);
                services.AddActiveEntities();
            }

            services.AddDashboard(options => options.Enabled()
                .Authorize(authorization => authorization.UseExistingScheme("TestScheme").RequireRole(Role.Administrators))
                .WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Auditing.Dashboard.DashboardEndpoints>());

            // Mock external HTTP services only
            ReplaceService(services, this.WeatherAgent);
            ReplaceService(services, this.GeocodingClient);

            // Fake current user accessor
            this.CurrentUserAccessor ??= CreateFakeCurrentUserAccessor();
            ReplaceService(services, this.CurrentUserAccessor);

            // Add test authentication so [RequireAuthorization] passes
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "TestScheme";
                options.DefaultChallengeScheme = "TestScheme";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                "TestScheme", _ => { });

            // Configure logging with xUnit output
            services.AddLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Debug);
                logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
                if (this.output is not null)
                {
                    logging.AddProvider(new XunitLoggerProvider(this.output));
                }
            });
        });
    }

    private void RequireOwnedTarget(CoreDbContext context)
    {
        if (string.IsNullOrWhiteSpace(this.sqlServerConnectionString)) { return; }

        var expected = new SqlConnectionStringBuilder(this.sqlServerConnectionString);
        var actual = context.Database.GetDbConnection();
        if (!string.Equals(actual.DataSource, expected.DataSource, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(actual.Database, expected.InitialCatalog, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The fixture requires its independently owned SQL Server and catalog before database access.");
        }
    }

    /// <summary>
    /// Removes ActiveEntity registrations so SQL tests can re-add the shared Core module registrations.
    /// </summary>
    private static void RemoveActiveEntityRegistrations(IServiceCollection services)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var serviceType = services[i].ServiceType;
            if (serviceType.IsGenericType &&
                (serviceType.GetGenericTypeDefinition() == typeof(IActiveEntityEntityProvider<,>) ||
                 serviceType.GetGenericTypeDefinition() == typeof(IActiveEntityBehavior<>)))
            {
                services.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Replaces all registrations of TService with a singleton instance.
    /// </summary>
    private static void ReplaceService<TService>(IServiceCollection services, TService instance)
        where TService : class
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(TService))
            {
                services.RemoveAt(i);
            }
        }

        services.AddSingleton(instance);
    }

    /// <summary>
    /// Creates a fake ICurrentUserAccessor that returns a test user.
    /// </summary>
    private static ICurrentUserAccessor CreateFakeCurrentUserAccessor()
    {
        var fake = Substitute.For<ICurrentUserAccessor>();
        fake.UserId.Returns(TestData.TestUserId);
        fake.UserName.Returns("Test User");
        fake.IsAuthenticated.Returns(true);
        return fake;
    }
}

/// <summary>
/// Test authentication handler that returns a fully authenticated user
/// with both regular and admin roles for integration testing.
/// </summary>
public class TestAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, TestData.TestUserId),
            new Claim(ClaimTypes.Name, "Test User"),
            new Claim(ClaimTypes.Role, Role.Administrators)
        };

        var identity = new ClaimsIdentity(claims, "TestScheme");
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, "TestScheme");

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
