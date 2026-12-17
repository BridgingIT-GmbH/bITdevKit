// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests.Subscriptions;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Core;
using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;
using Microsoft.Data.SqlClient;

/// <summary>Exercises the two modules against a fresh SQL Server database per test.</summary>
/// <example><code>await tests.Downgrade_PreservesCitiesAndRechecksAccess(false);</code></example>
[Collection(WeatherFiestaSqlServerCollection.Name)]
public sealed class ModuleCommunicationTests(WeatherFiestaSqlServerFixture fixture, ITestOutputHelper output)
{
    /// <summary>Verifies that each context maps only its own module's entities in the shared database.</summary>
    /// <example><code>await tests.ModuleContexts_KeepEntityMappingsSeparate();</code></example>
    [Fact]
    public async Task ModuleContexts_KeepEntityMappingsSeparate()
    {
        await using var host = this.CreateHost();
        using var scope = host.Services.CreateScope();

        var core = scope.ServiceProvider.GetRequiredService<CoreDbContext>().Model;
        var subscriptions = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>().Model;

        core.FindEntityType(typeof(City)).GetSchema().ShouldBe("core");
        core.FindEntityType(typeof(UserSubscription)).ShouldBeNull();
        subscriptions.FindEntityType(typeof(UserSubscription)).GetSchema().ShouldBe("subscriptions");
        subscriptions.FindEntityType(typeof(City)).ShouldBeNull();
    }

    /// <summary>Checks both directions of communication without starting the web host or contacting SQL Server.</summary>
    /// <example><code>await tests.Contracts_IdentifyBothModulesInEitherOrder(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contracts_IdentifyBothModulesInEitherOrder(bool subscriptionsFirst)
    {
        var services = new ServiceCollection().AddLogging().AddOptions();
        WeatherFiestaApplicationTestHost.RegisterModules(services, fixture.ConnectionString, subscriptionsFirst);
        services.AddNotifier().AddHandlers();
        await using var host = services.BuildServiceProvider();

        var sut = host.GetRequiredService<IModuleRegistry>().Contracts;

        sut.Count.ShouldBe(3);
        Verify(typeof(ISubscriptionContract), ModuleContractKind.Pull, "subscriptions", "core", typeof(WeatherAccessService));
        Verify(typeof(SubscriptionChangedNotification), ModuleContractKind.Push, "subscriptions", "core", typeof(SubscriptionChangedHandler));
        Verify(typeof(UserDeletedNotification), ModuleContractKind.Push, "core", "subscriptions", typeof(UserDeletedHandler));

        void Verify(Type type, ModuleContractKind kind, string provider, string consumer, Type handler)
        {
            var contract = sut.Single(c => c.ContractType == type);
            contract.Kind.ShouldBe(kind);
            contract.Provider.Name.ShouldBe(provider);
            var dependency = contract.Consumers.Single();
            dependency.Module.Name.ShouldBe(consumer);
            dependency.ConsumerType.ShouldBe(handler);
        }
    }

    /// <summary>Checks read access, notification delivery and the effect of a failing subscriber.</summary>
    /// <example><code>await tests.Downgrade_PreservesCitiesAndRechecksAccess(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Downgrade_PreservesCitiesAndRechecksAccess(bool failWarning)
    {
        var warnings = new WarningLog(failWarning);
        await using var host = this.CreateHost(services => services.AddSingleton<ILogger<SubscriptionChangedHandler>>(warnings));
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        // Each API request gets a fresh scope and therefore its own EF change tracker.
        async Task<Result<T>> Send<T>(IRequest<T> request)
        {
            using var requestScope = host.Services.CreateScope();
            return await requestScope.ServiceProvider.GetRequiredService<IRequester>().SendAsync(request);
        }

        (await Send(new ForecastExportAccessQuery())).IsFailure.ShouldBeTrue();
        var upgraded = await Send(ChangePlan("Basic"));
        upgraded.IsSuccess.ShouldBeTrue(string.Join(", ", upgraded.Messages));
        (await Send(new ForecastExportAccessQuery())).IsSuccess.ShouldBeTrue();

        var countryCode = CountryCode.Create("DE").ThrowIfFailed().Value;
        for (var index = 1; index <= 3; index++)
        {
            var city = City.Create("Town " + index, countryCode, "Europe/Berlin",
                GeoCoordinate.Create(50 + index, 10).Value, 9000000 + index);
            db.Cities.Add(city);
            db.UserCities.Add(UserCity.Create(TestData.TestUserId, city.Id, isPrimary: false, displayOrder: index));
        }

        await db.SaveChangesAsync();
        var downgraded = await Send(ChangePlan("Free"));

        downgraded.IsSuccess.ShouldBeTrue(string.Join(", ", downgraded.Messages));
        (await Send(new ForecastExportAccessQuery())).IsFailure.ShouldBeTrue();
        (await db.UserCities.CountAsync(row => row.UserId == TestData.TestUserId)).ShouldBe(4);
        warnings.Count.ShouldBe(1);
    }

    /// <summary>Repeated seeding preserves a plan changed by an administrator between starts.</summary>
    /// <example><code>await tests.Seeding_PreservesAnUpgradedPlan();</code></example>
    [Fact]
    public async Task Seeding_PreservesAnUpgradedPlan()
    {
        await using var host = this.CreateHost();
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        var sut = new SubscriptionsSeederTask(db, scope.ServiceProvider.GetRequiredService<IDatabaseReadyService>());
        var user = FakeUsers.Starwars.Single(u => u.Email == "han.solo@starwars.com");
        await sut.ExecuteAsync(CancellationToken.None);
        var plan = await db.UserSubscriptions.SingleAsync(s => s.UserId == user.Id);
        plan.Plan.ShouldBe(SubscriptionPlan.Free);
        plan.ChangePlan(SubscriptionPlan.Basic, SubscriptionBillingCycle.Monthly);
        await db.SaveChangesAsync();

        await sut.ExecuteAsync(CancellationToken.None);

        var stored = await db.UserSubscriptions.AsNoTracking().SingleAsync(s => s.UserId == user.Id);
        stored.Plan.ShouldBe(SubscriptionPlan.Basic);
    }

    /// <summary>A rejected publication rolls back the plan update before any subscriber runs.</summary>
    /// <example><code>await tests.SchedulingFailure_RollsBackUpgrade();</code></example>
    [Fact]
    public async Task SchedulingFailure_RollsBackUpgrade()
    {
        await using var host = this.CreateHost(services => services.AddSingleton<INotifier, NoOpNotifier>());
        await host.ResetDatabaseAsync();

        using (var scope = host.Services.CreateScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<IRequester>().SendAsync(ChangePlan("Basic"));
            result.IsFailure.ShouldBeTrue();
            result.Messages.ShouldContain(message => message.Contains("deferred publication"));
        }

        using var check = host.Services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        (await db.UserSubscriptions.AsNoTracking().SingleAsync()).Plan.ShouldBe(SubscriptionPlan.Free);
    }

    /// <summary>A committed admin deletion removes the subscription and tolerates repeat delivery.</summary>
    /// <example><code>await tests.AdminDeletion_RemovesSubscriptionOnce();</code></example>
    [Fact]
    public async Task AdminDeletion_RemovesSubscriptionOnce()
    {
        await using var host = this.CreateHost();
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();

        var result = await scope.ServiceProvider.GetRequiredService<IRequester>()
            .SendAsync(new AdminUserDeleteCommand(TestData.TestUserId));
        result.IsSuccess.ShouldBeTrue(string.Join(", ", result.Messages));
        (await db.UserSubscriptions.AsNoTracking().SingleAsync()).AuditState.IsDeleted().ShouldBeTrue();
        var repeated = await scope.ServiceProvider.GetRequiredService<INotifier>()
            .PublishAsync(new UserDeletedNotification(TestData.TestUserId));
        repeated.IsSuccess.ShouldBeTrue();
    }

    /// <summary>Verifies that a self-service profile deletion preserves the plan.</summary>
    /// <example><code>await tests.SelfServiceDeletion_KeepsSubscription();</code></example>
    [Fact]
    public async Task SelfServiceDeletion_KeepsSubscription()
    {
        await using var host = this.CreateHost();
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IRequester>().SendAsync(new UserDeleteCommand());

        result.IsSuccess.ShouldBeTrue();
        (await scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>().UserSubscriptions.AnyAsync()).ShouldBeTrue();
    }

    /// <summary>Counts excess-city warnings and can simulate failure after dispatch.</summary>
    /// <example><code>var warnings = new WarningLog(true);</code></example>
    public sealed class WarningLog(bool fail) : ILogger<SubscriptionChangedHandler>
    {
        /// <summary>Gets the number of excess-city warnings.</summary>
        /// <example><code>warnings.Count.ShouldBe(1);</code></example>
        public int Count { get; private set; }

        /// <inheritdoc/>
        public IDisposable BeginScope<TState>(TState state) => null;

        /// <inheritdoc/>
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        /// <inheritdoc/>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning && formatter(state, exception).Contains("saved cities exceed"))
            {
                this.Count++;
                if (fail)
                {
                    throw new InvalidOperationException("Simulated subscriber failure");
                }
            }
        }
    }

    private static AdminUserSubscriptionUpdateCommand ChangePlan(string plan) => new()
    {
        UserId = TestData.TestUserId,
        Model = new AdminSubscriptionUpdateModel { Plan = plan, Status = "Active", BillingCycle = "Monthly" }
    };

    private WeatherFiestaApplicationTestHost CreateHost(Action<IServiceCollection> configure = null)
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"WeatherFiesta_{Guid.NewGuid():N}" };
        var host = new WeatherFiestaApplicationTestHost(connection.ConnectionString, output);
        host.Build(configure);
        return host;
    }
}
