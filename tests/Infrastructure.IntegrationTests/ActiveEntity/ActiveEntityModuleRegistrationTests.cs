// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.ActiveEntity;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises distinct Active Entity configurations in modules registered in one host.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityModuleRegistrationTests</code></example>
public class ActiveEntityModuleRegistrationTests
{
    /// <summary>Persists entities using each module's provider and behaviors in either registration order.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AddModules_ActiveEntityDefaults_ApplyOnlyToOwningModule</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddModules_ActiveEntityDefaults_ApplyOnlyToOwningModule(bool reverse)
    {
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = new ServiceCollection().AddLogging();
        services.AddScoped<OperationTrace>();
        var customers = new RegistrationModule<Customer>("customers", s => s.AddActiveEntity(c =>
        {
            c.For<Customer, CustomerId>().AddLoggingBehavior();
            c.UseInMemoryProvider();
            c.AddLoggingBehavior().AddAuditStateBehavior(o => o.EnableSoftDelete().AuditUser("customers"));
            c.AddBehavior<TraceBehavior<Customer>>();
        }));
        var orders = new RegistrationModule<ModuleOrder>("orders", s =>
        {
            s.AddDbContext<OrdersContext>(o => o.UseSqlite(database));
            s.AddActiveEntity(c =>
            {
                c.For<ModuleOrder, Guid>().AddBehaviorType(typeof(OrderLifecycleBehavior));
                c.UseEntityFrameworkProvider<OrdersContext>();
                c.AddLoggingBehavior().AddBehavior<TraceBehavior<ModuleOrder>>();
            });
        });
        services.AddModules(optionsAction: m =>
        {
            m.WithModule(reverse ? orders : customers);
            m.WithModule(reverse ? customers : orders);
        });
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = root.CreateAsyncScope();
        var sut = scope.ServiceProvider;
        var databaseContext = sut.GetRequiredService<OrdersContext>();
        await databaseContext.Database.EnsureCreatedAsync();
        var customerContext = GetContext<Customer, CustomerId>(sut);
        var orderContext = GetContext<ModuleOrder, Guid>(sut);
        var customer = new Customer { FirstName = "Sam", LastName = "Reed" };
        var order = new ModuleOrder();

        var customerInsert = await customer.InsertAsync(customerContext);
        var orderInsert = await order.InsertAsync(orderContext);
        databaseContext.ChangeTracker.Clear();
        var loadedCustomer = await Customer.FindOneAsync(customerContext, customer.Id);
        var loadedOrder = await ModuleOrder.FindOneAsync(orderContext, order.Id);

        customerInsert.IsSuccess.ShouldBeTrue(customerInsert.ToString());
        orderInsert.IsSuccess.ShouldBeTrue(orderInsert.ToString());
        loadedCustomer.Value.AuditState.CreatedBy.ShouldBe("customers");
        loadedOrder.Value.Description.ShouldBe("Prepared by the orders module");
        customerContext.Provider.ShouldBeOfType<ActiveEntityInMemoryProvider<Customer, CustomerId>>();
        orderContext.Provider.ShouldBeOfType<EntityFrameworkActiveEntityProvider<ModuleOrder, Guid, OrdersContext>>();
        customerContext.Behaviors.OfType<ActiveEntityLoggingBehavior<Customer>>().ShouldHaveSingleItem();
        orderContext.Behaviors.OfType<ActiveEntityLoggingBehavior<ModuleOrder>>().ShouldHaveSingleItem();
        root.GetRequiredService<ActiveEntityRegistry>().Descriptors
            .Select(d => d.EntityType).ShouldBe([typeof(Customer), typeof(ModuleOrder)], ignoreOrder: true);
        sut.GetRequiredService<OperationTrace>().Calls.ShouldBe(
        [
            (typeof(Customer), typeof(Customer), customerContext.Provider.GetType(), "InsertAsync"),
            (typeof(ModuleOrder), typeof(ModuleOrder), orderContext.Provider.GetType(), "InsertAsync"),
            (typeof(Customer), typeof(Customer), customerContext.Provider.GetType(), "FindOneAsync"),
            (typeof(ModuleOrder), typeof(ModuleOrder), orderContext.Provider.GetType(), "FindOneAsync")
        ]);
    }

    private static ActiveEntityContext<TEntity, TId> GetContext<TEntity, TId>(IServiceProvider services)
        where TEntity : ActiveEntity<TEntity, TId> =>
        new(services.GetRequiredService<IActiveEntityEntityProvider<TEntity, TId>>(),
            services.GetServices<IActiveEntityBehavior<TEntity>>());

    private sealed class RegistrationModule<TEntity>(string name, Action<IServiceCollection> register) : ModuleBase(name)
    {
        public override IServiceCollection Register(IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment)
        {
            register(services);
            return services;
        }

        public override IApplicationBuilder Use(IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment) => app;
    }

    private sealed class ModuleOrder : ActiveEntity<ModuleOrder, Guid>
    {
        public string Description { get; set; }
    }

    private sealed class OrdersContext(DbContextOptions<OrdersContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) =>
            builder.Entity<ModuleOrder>().Ignore(e => e.DomainEvents);
    }

    private sealed class OrderLifecycleBehavior : ActiveEntityBehaviorBase<ModuleOrder>
    {
        public override Task<Result> BeforeInsertAsync(ModuleOrder entity, CancellationToken cancellationToken)
        {
            entity.Description = "Prepared by the orders module";
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class OperationTrace
    {
        public List<(Type Module, Type Entity, Type Provider, string Operation)> Calls { get; } = [];
    }

    private sealed class TraceBehavior<TModule>(OperationTrace trace) : IActiveEntityOperationBehavior
    {
        public Task<TResult> ExecuteAsync<TResult>(
            Type entityType, Type providerType, string operation, Func<Task<TResult>> next, CancellationToken cancellationToken)
        {
            trace.Calls.Add((typeof(TModule), entityType, providerType, operation));
            return next();
        }
    }
}
