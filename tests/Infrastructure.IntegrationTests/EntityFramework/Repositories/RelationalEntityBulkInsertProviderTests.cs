// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Outbox;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using CustomerContractContext = BridgingIT.DevKit.Infrastructure.IntegrationTests.ActiveEntity.ActiveEntityProviderContractTests.ContractContext;

/// <summary>Runs one bulk insert contract through the injected and ActiveEntity APIs.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~RelationalEntityBulkInsertProviderTests</code></example>
[IntegrationTest("Infrastructure")]
public abstract class RelationalEntityBulkInsertProviderTests(string provider, TestEnvironmentFixture fixture = null)
{
    /// <summary>Checks detached typed keys, native callback behavior, and explicitly selected decorators.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsert_Standalone_PersistsTypedKeysAndDecorators</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BulkInsert_Standalone_PersistsTypedKeysAndDecorators(bool activeEntity) => this.WithCustomerBulkAsync(async sp =>
    {
        var observed = 0;
        var assigned = NewCustomer("Assigned", CustomerId.Create());
        var generated = NewCustomer("Generated");
        assigned.BeforeInsert = generated.BeforeInsert = () => observed++;

        await using (var scope = sp.CreateAsyncScope())
        {
            var sut = GetCustomerContext(scope.ServiceProvider);
            var inserter = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<Customer>>();
            var bulk = activeEntity ? await Customer.BulkInsertAsync(sut, [assigned, generated])
                : await inserter.InsertAsync([assigned, generated]);
            bulk.ShouldBeSuccess();
            bulk.Value.ShouldBe(2L);
            observed.ShouldBe(0);
            generated.Id.ShouldNotBeNull();
            generated.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
            var db = scope.ServiceProvider.GetRequiredService<CustomerContractContext>();
            db.ChangeTracker.Entries<Customer>().ShouldBeEmpty();
            var ordinary = NewCustomer("Ordinary");
            ordinary.BeforeInsert = () => observed++;
            (await ordinary.InsertAsync(sut)).ShouldBeSuccess();
            observed.ShouldBe(1);
        }

        await using var verify = sp.CreateAsyncScope();
        var database = verify.ServiceProvider.GetRequiredService<CustomerContractContext>();
        var persisted = await database.Set<Customer>().AsNoTracking().ToListAsync();
        var stored = persisted.Single(c => c.Id == generated.Id);
        stored.Id.ShouldBe(generated.Id);
        stored.Email.Value.ShouldBe(generated.Email.Value);
        (stored.AuditState.CreatedDate - generated.AuditState.CreatedDate).Duration().ShouldBeLessThan(TimeSpan.FromMilliseconds(1));
        stored.ConcurrencyVersion.ShouldBe(generated.ConcurrencyVersion);
        persisted.ShouldContain(c => c.Id == assigned.Id);
    }, batchSize: 2);

    /// <summary>Verifies that ordinary and native writes share commit, rollback, and caller-state restoration.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsert_CallerTransaction_SharesCompletion</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BulkInsert_CallerTransaction_SharesCompletion(bool commit) => this.WithCustomerBulkAsync(async sp =>
    {
        var ordinary = NewCustomer("Ordinary");
        var bulk = NewCustomer("Bulk");
        var previousAudit = bulk.AuditState.CreatedDate;
        await using (var scope = sp.CreateAsyncScope())
        {
            var sut = GetCustomerContext(scope.ServiceProvider);
            var result = await Customer.WithTransactionAsync<long>(sut, async c =>
            {
                (await ordinary.InsertAsync(c)).ShouldBeSuccess();
                var inserted = await Customer.BulkInsertAsync(c, [bulk]);
                inserted.ShouldBeSuccess();
                inserted.Value.ShouldBe(1L);
                bulk.Id.ShouldNotBeNull();
                return commit ? inserted : Result<long>.Failure(new InvalidOperationError("Requested rollback."));
            });
            result.IsSuccess.ShouldBe(commit, result.ToString());
            if (!commit)
            {
                result.Errors.ShouldContain(error => error is InvalidOperationError && error.Message == "Requested rollback.");
            }
        }

        await using var verify = sp.CreateAsyncScope();
        var database = verify.ServiceProvider.GetRequiredService<CustomerContractContext>();
        (await database.Set<Customer>().CountAsync()).ShouldBe(commit ? 2 : 0);
        if (!commit)
        {
            bulk.Id.ShouldBeNull();
            bulk.ConcurrencyVersion.ShouldBe(Guid.Empty);
            bulk.AuditState.CreatedDate.ShouldBe(previousAudit);
        }
    });

    /// <summary>Checks graph preflight and rolls back an earlier physical batch when a later row violates a key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsert_DuplicateAndGraph_LeaveNoPartialRows</code></example>
    [Fact]
    public Task BulkInsert_DuplicateAndGraph_LeaveNoPartialRows() => this.WithCustomerBulkAsync(async sp =>
    {
        var known = NewCustomer("Existing", CustomerId.Create());
        var graph = NewCustomer("Graph");
        graph.Orders.Add(new Order());
        var partial = NewCustomer("Partial", CustomerId.Create());
        await using (var scope = sp.CreateAsyncScope())
        {
            var sut = GetCustomerContext(scope.ServiceProvider);
            (await known.InsertAsync(sut)).ShouldBeSuccess();
            (await Customer.BulkInsertAsync(sut, [graph])).HasError<EntityBulkInsertPreconditionError>().ShouldBeTrue();
            graph.Id.ShouldBeNull();

            (await sut.Provider.BeginTransactionAsync()).ShouldBeSuccess();
            (await NewCustomer("Kept").InsertAsync(sut)).ShouldBeSuccess();
            var rejected = await Customer.BulkInsertAsync(sut, [partial, NewCustomer("Duplicate", known.Id)]);
            rejected.HasError<EntityBulkInsertProviderError>().ShouldBeTrue();
            (await sut.Provider.CommitTransactionAsync()).ShouldBeSuccess();
        }

        await using var verify = sp.CreateAsyncScope();
        var database = verify.ServiceProvider.GetRequiredService<CustomerContractContext>();
        var names = await database.Set<Customer>().OrderBy(c => c.FirstName).Select(c => c.FirstName).ToListAsync();
        names.ShouldBe(["Existing", "Kept"]);
        partial.ConcurrencyVersion.ShouldBe(Guid.Empty);
    });

    /// <summary>Checks that the injected API joins a caller-owned EF transaction and leaves completion to the caller.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_CallerTransaction_LeavesCompletionToCaller</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task InsertAsync_CallerTransaction_LeavesCompletionToCaller(bool commit) => this.WithCustomerBulkAsync(async sp =>
    {
        var customer = NewCustomer("Transactional");
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CustomerContractContext>();
            var sut = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<Customer>>();
            await using var tx = await db.Database.BeginTransactionAsync();

            var inserted = await sut.InsertAsync([customer]);

            inserted.ShouldBeSuccess();
            inserted.Value.ShouldBe(1L);
            db.Database.CurrentTransaction.ShouldBeSameAs(tx);
            await (commit ? tx.CommitAsync() : tx.RollbackAsync());
        }

        await using var verify = sp.CreateAsyncScope();
        var stored = verify.ServiceProvider.GetRequiredService<CustomerContractContext>();
        (await stored.Set<Customer>().AnyAsync(c => c.Id == customer.Id)).ShouldBe(commit);
    });

    /// <summary>Verifies direct bulk transaction rollback when the second write violates a key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_LateDuplicate_RollsBackStandaloneBatch</code></example>
    [Fact]
    public Task InsertAsync_LateDuplicate_RollsBackStandaloneBatch() => this.WithCustomerBulkAsync(async sp =>
    {
        var id = CustomerId.Create();
        await using (var scope = sp.CreateAsyncScope())
        {
            var sut = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<Customer>>();

            var result = await sut.InsertAsync([NewCustomer("First", id), NewCustomer("Duplicate", id)]);

            result.HasError<EntityBulkInsertProviderError>().ShouldBeTrue();
        }

        await using var verify = sp.CreateAsyncScope();
        var stored = verify.ServiceProvider.GetRequiredService<CustomerContractContext>();
        (await stored.Set<Customer>().CountAsync()).ShouldBe(0);
    });

    /// <summary>Verifies that a failed batch leaves the caller's earlier and later writes intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_LateDuplicate_RollsBackBatchInsideCallerTransaction</code></example>
    [Fact]
    public Task InsertAsync_LateDuplicate_RollsBackBatchInsideCallerTransaction() => this.WithCustomerBulkAsync(async sp =>
    {
        var known = NewCustomer("Earlier", CustomerId.Create());
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CustomerContractContext>();
            var sut = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<Customer>>();
            await using var tx = await db.Database.BeginTransactionAsync();
            (await known.InsertAsync(GetCustomerContext(scope.ServiceProvider))).ShouldBeSuccess();

            var result = await sut.InsertAsync([NewCustomer("Partial"), NewCustomer("Duplicate", known.Id)]);

            result.HasError<EntityBulkInsertProviderError>().ShouldBeTrue();
            db.Database.CurrentTransaction.ShouldBeSameAs(tx);
            (await sut.InsertAsync([NewCustomer("Later")])).ShouldBeSuccess();
            await tx.CommitAsync();
        }

        await using var verify = sp.CreateAsyncScope();
        var stored = verify.ServiceProvider.GetRequiredService<CustomerContractContext>();
        var names = await stored.Set<Customer>().OrderBy(c => c.FirstName).Select(c => c.FirstName).ToListAsync();
        names.ShouldBe(["Earlier", "Later"]);
    });

    /// <summary>Checks that both APIs propagate cancellation before persisting a batch.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsert_Canceled_LeavesDatabaseEmpty</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BulkInsert_Canceled_LeavesDatabaseEmpty(bool activeEntity) => this.WithCustomerBulkAsync(async sp =>
    {
        var customer = NewCustomer("Canceled");
        var ct = new CancellationToken(canceled: true);
        await using (var scope = sp.CreateAsyncScope())
        {
            var sut = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<Customer>>();
            var context = GetCustomerContext(scope.ServiceProvider);

            await Should.ThrowAsync<OperationCanceledException>(() => activeEntity
                ? Customer.BulkInsertAsync(context, [customer], ct)
                : sut.InsertAsync([customer], ct));
        }

        await using var verify = sp.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<CustomerContractContext>();
        (await db.Set<Customer>().CountAsync()).ShouldBe(0);
    });

    /// <summary>Qualifies typed foreign keys, converted values, and decimal precision through the relational writers.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_ConvertedValues_RoundTrip</code></example>
    [Fact]
    public Task InsertAsync_ConvertedValues_RoundTrip() => this.WithCustomerBulkAsync(async sp =>
    {
        var customer = NewCustomer("OrderOwner", CustomerId.Create());
        var order = new Order
        {
            Id = OrderId.Create(),
            CustomerId = customer.Id,
            Currency = Currency.Create("EUR"),
            Status = OrderStatus.Shipped,
            Subtotal = 12.34m,
            DateSubmitted = new DateTimeOffset(2026, 3, 12, 14, 30, 0, TimeSpan.Zero)
        };
        await using (var scope = sp.CreateAsyncScope())
        {
            var parent = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<Customer>>();
            (await parent.InsertAsync([customer])).ShouldBeSuccess();
            var sut = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<Order>>();

            var result = await sut.InsertAsync([order]);

            result.ShouldBeSuccess();
            result.Value.ShouldBe(1L);
        }

        await using var verify = sp.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<CustomerContractContext>();
        var stored = await db.Set<Order>().AsNoTracking().SingleAsync();
        stored.Id.ShouldBe(order.Id);
        stored.CustomerId.ShouldBe(customer.Id);
        stored.Currency.Code.ShouldBe("EUR");
        stored.Status.ShouldBe(OrderStatus.Shipped);
        stored.Subtotal.ShouldBe(12.34m);
        stored.DateSubmitted.ShouldBe(order.DateSubmitted);
    });

    /// <summary>Checks that the injected path stores an owned reference and rejects populated owned collections.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_OwnedValues_EnforcesRootTableBoundary</code></example>
    [Fact]
    public Task InsertAsync_OwnedValues_EnforcesRootTableBoundary() => this.WithBulkAsync<BulkContractContext>(services =>
        services.AddEntityFrameworkBulkInserter<PersonStub, BulkContractContext>(), async sp =>
    {
        const string email = "bulk.owned@example.com";
        var person = new PersonStub("Bulk", "Owned", email, 42, Status.Active);
        var graph = new PersonStub("Bulk", "Graph", "bulk.graph@example.com", 42).AddLocation(
            LocationStub.Create("Office", "Main Street", "1", "12345", "Berlin", "DE"));
        await using (var scope = sp.CreateAsyncScope())
        {
            var sut = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<PersonStub>>();

            var inserted = await sut.InsertAsync([person]);
            var rejected = await sut.InsertAsync([graph]);

            inserted.ShouldBeSuccess();
            inserted.Value.ShouldBe(1L);
            rejected.HasError<EntityBulkInsertPreconditionError>().ShouldBeTrue();
        }

        await using var verify = sp.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<BulkContractContext>();
        var stored = await db.Set<PersonStub>().AsNoTracking().SingleAsync();
        stored.Email.Value.ShouldBe(email);
        stored.Status.ShouldBe(Status.Active);
    });

    /// <summary>Checks atomic insertion of the root and its outbox row, including a failure after the native write.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_Outbox_CommitsOrRollsBackWithRoot</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task InsertAsync_Outbox_CommitsOrRollsBackWithRoot(bool serialize) => this.WithBulkAsync<BulkContractContext>(services =>
        services.AddEntityFrameworkBulkInserter<BulkInsertDecoratedPersonStub, BulkContractContext>()
            .WithBehavior((inner, sp) => new EntityBulkInserterOutboxDomainEventBehavior<BulkInsertDecoratedPersonStub, BulkContractContext>(
                sp.GetRequiredService<BulkContractContext>(), inner,
                options: serialize ? null : new OutboxDomainEventOptions { Serializer = new ThrowingSerializer() }))
            .WithBehavior<EntityBulkInserterAuditStateBehavior<BulkInsertDecoratedPersonStub>>()
            .WithBehavior<EntityBulkInserterConcurrencyBehavior<BulkInsertDecoratedPersonStub>>()
            .WithBehavior<EntityBulkInserterDomainEventBehavior<BulkInsertDecoratedPersonStub>>(), async sp =>
    {
        var person = new BulkInsertDecoratedPersonStub { Name = "Bulk outbox" };
        await using (var scope = sp.CreateAsyncScope())
        {
            var sut = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<BulkInsertDecoratedPersonStub>>();
            if (serialize)
            {
                (await sut.InsertAsync([person])).ShouldBeSuccess();
                person.DomainEvents.GetAll().ShouldBeEmpty();
            }
            else
            {
                await Should.ThrowAsync<InvalidOperationException>(() => sut.InsertAsync([person]));
            }
        }

        await using var verify = sp.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<BulkContractContext>();
        var stored = await db.Set<BulkInsertDecoratedPersonStub>().AsNoTracking().SingleOrDefaultAsync();
        (await db.OutboxDomainEvents.CountAsync()).ShouldBe(serialize ? 1 : 0);
        if (serialize)
        {
            stored.ShouldNotBeNull();
            stored.ConcurrencyVersion.ShouldBe(person.ConcurrencyVersion);
            stored.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
            stored.AuditState.CreatedDate.ShouldBeGreaterThan(DateTimeOffset.MinValue);
        }
        else
        {
            stored.ShouldBeNull();
        }
    });

    /// <summary>Checks that context registration supplies one strategy and that generated defaults stay in the database.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_IdentityAndDefaults_FollowOptions</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task InsertAsync_IdentityAndDefaults_FollowOptions(bool keepIdentity) => this.WithBulkAsync<BulkContractContext>(services =>
        services.AddEntityFrameworkBulkInserter<GeneratedBulkRow, BulkContractContext>(
            new EntityBulkInsertOptions { KeepGeneratedIdentityValues = keepIdentity }), async sp =>
    {
        var row = new GeneratedBulkRow { Id = 42, Name = "Quoted table" };
        await using (var scope = sp.CreateAsyncScope())
        {
            var sut = scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<GeneratedBulkRow>>();
            var db = scope.ServiceProvider.GetRequiredService<BulkContractContext>();
            var strategy = scope.ServiceProvider.GetServices<IEntityBulkInsertProvider>().ShouldHaveSingleItem();
            strategy.ProviderName.ShouldBe(db.Database.ProviderName);
            strategy.IsSupported.ShouldBeTrue();

            var inserted = await sut.InsertAsync([row]);

            inserted.ShouldBeSuccess();
            inserted.Value.ShouldBe(1L);
            row.Id.ShouldBe(42);
            row.Label.ShouldBeNull();
        }

        await using var verify = sp.CreateAsyncScope();
        var stored = await verify.ServiceProvider.GetRequiredService<BulkContractContext>().Set<GeneratedBulkRow>().SingleAsync();
        stored.Id.ShouldBe(keepIdentity ? 42 : 1);
        stored.Label.ShouldBe("Database default");
    });

    private Task WithCustomerBulkAsync(Func<IServiceProvider, Task> test, int batchSize = 1) => this.WithBulkAsync<CustomerContractContext>(services =>
    {
        services.AddEntityFrameworkBulkInserter<Customer, CustomerContractContext>(new EntityBulkInsertOptions { BatchSize = batchSize })
            .WithBehavior<EntityBulkInserterAuditStateBehavior<Customer>>()
            .WithBehavior<EntityBulkInserterConcurrencyBehavior<Customer>>();
        services.AddEntityFrameworkBulkInserter<Order, CustomerContractContext>();
        services.AddActiveEntity(c => c.For<Customer, CustomerId>().UseEntityFrameworkProvider<CustomerContractContext>());
    }, test);

    protected async Task WithBulkAsync<TContext>(Action<IServiceCollection> configure, Func<IServiceProvider, Task> test,
        Action<NpgsqlDbContextOptionsBuilder> postgresOptions = null)
        where TContext : DbContext
    {
        var name = $"EntityBulk_{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        switch (provider)
        {
            case "SqlServer":
                services.AddSqlServerDbContext<TContext>(fixture.CreateSqlConnectionString(name));
                break;
            case "PostgreSql":
                services.AddPostgresDbContext<TContext>(fixture.CreatePostgresConnectionString(name), postgresOptions);
                break;
            case "Sqlite":
                services.AddSqliteDbContext<TContext>($"Data Source={Path.Combine(Path.GetTempPath(), name + ".db")};Pooling=False");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(provider));
        }

        configure(services);
        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var schema = sp.CreateAsyncScope();
        var database = schema.ServiceProvider.GetRequiredService<TContext>();
        try
        {
            await database.Database.EnsureCreatedAsync();
            await test(sp);
        }
        finally
        {
            await database.Database.EnsureDeletedAsync();
        }
    }

    private static ActiveEntityContext<Customer, CustomerId> GetCustomerContext(IServiceProvider sp) =>
        new(sp.GetRequiredService<IActiveEntityEntityProvider<Customer, CustomerId>>(), []);

    private static Customer NewCustomer(string name, CustomerId id = null) => new()
    {
        Id = id,
        FirstName = name,
        LastName = "Example",
        Email = EmailAddressStub.Create($"{name}@example.com")
    };

    /// <summary>Maps the ordinary entities and outbox for the injected bulk contract.</summary>
    /// <example><code>await using var db = new BulkContractContext(options);</code></example>
    public sealed class BulkContractContext(DbContextOptions<BulkContractContext> options) : DbContext(options), IOutboxDomainEventContext
    {
        /// <summary>Gets or sets the outbox associated with the test database.</summary>
        /// <example><code>var count = await db.OutboxDomainEvents.CountAsync();</code></example>
        public DbSet<OutboxDomainEvent> OutboxDomainEvents { get; set; }

        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.ApplyConfiguration(new PersonStubEntityTypeConfiguration());
            builder.ApplyConfiguration(new BulkInsertDecoratedPersonStubEntityTypeConfiguration());
            var generated = builder.Entity<GeneratedBulkRow>();
            generated.ToTable("Bulk Rows", this.Database.IsSqlite() ? null : "bulk contract");
            generated.Property(r => r.Name).HasColumnName("Row Name").HasMaxLength(128);
            generated.Property(r => r.Label).HasDefaultValue("Database default");
        }
    }

    /// <summary>Represents a detached root with a database identity and default.</summary>
    /// <example><code>var row = new GeneratedBulkRow { Name = "Example" };</code></example>
    public sealed class GeneratedBulkRow : Entity<int>
    {
        /// <summary>Gets or sets the row's writable name.</summary>
        /// <example><code>row.Name = "Example";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets the value initialized by the database on insert.</summary>
        /// <example><code>var label = row.Label;</code></example>
        public string Label { get; set; }
    }

    private sealed class ThrowingSerializer : ISerializer
    {
        public void Serialize(object value, Stream output) => throw new InvalidOperationException("Outbox projection failure.");

        public object Deserialize(Stream input, Type type) => throw new NotSupportedException();

        public T Deserialize<T>(Stream input) => throw new NotSupportedException();
    }
}

/// <summary>Runs the relational bulk insert contract on SQL Server in Testcontainers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqlServerRelationalEntityBulkInsertProviderTests</code></example>
[Collection(nameof(ActiveEntityTestEnvironmentCollection))]
public sealed class SqlServerRelationalEntityBulkInsertProviderTests(TestEnvironmentFixture fixture)
    : RelationalEntityBulkInsertProviderTests("SqlServer", fixture);

/// <summary>Runs the relational bulk insert contract on PostgreSQL in Testcontainers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PostgreSqlRelationalEntityBulkInsertProviderTests</code></example>
[Collection(nameof(ActiveEntityTestEnvironmentCollection))]
public sealed class PostgreSqlRelationalEntityBulkInsertProviderTests(TestEnvironmentFixture fixture)
    : RelationalEntityBulkInsertProviderTests("PostgreSql", fixture)
{
    /// <summary>Checks native and nullable PostgreSQL enums through both bulk entry points.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsert_NativeEnums_RoundTrip</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BulkInsert_NativeEnums_RoundTrip(bool activeEntity) => this.WithPostgresBulkAsync(async sp =>
    {
        var first = new NativeEnumBulkRow { Id = Guid.NewGuid(), State = TicketState.Open };
        var second = new NativeEnumBulkRow { Id = Guid.NewGuid(), State = TicketState.Closed, PreviousState = TicketState.Open };
        await using (var scope = sp.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var context = new ActiveEntityContext<NativeEnumBulkRow, Guid>(
                services.GetRequiredService<IActiveEntityEntityProvider<NativeEnumBulkRow, Guid>>(), []);
            var sut = services.GetRequiredService<IEntityBulkInserter<NativeEnumBulkRow>>();

            var result = activeEntity ? await NativeEnumBulkRow.BulkInsertAsync(context, [first, second])
                : await sut.InsertAsync([first, second]);

            result.ShouldBeSuccess();
            result.Value.ShouldBe(2L);
        }

        await using var verify = sp.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<PostgresBulkContractContext>();
        var rows = await db.Set<NativeEnumBulkRow>().ToDictionaryAsync(r => r.Id);
        rows[first.Id].State.ShouldBe(TicketState.Open);
        rows[first.Id].PreviousState.ShouldBeNull();
        rows[second.Id].State.ShouldBe(TicketState.Closed);
        rows[second.Id].PreviousState.ShouldBe(TicketState.Open);
    });

    /// <summary>Holds the table lock until the bulk timeout fires, then verifies that its caller can continue.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_CopyStartupTimeout_LeavesCallerTransactionUsable</code></example>
    [Fact]
    public Task InsertAsync_CopyStartupTimeout_LeavesCallerTransactionUsable() => this.WithPostgresBulkAsync(async sp =>
    {
        await using var blocker = sp.CreateAsyncScope();
        var locked = blocker.ServiceProvider.GetRequiredService<PostgresBulkContractContext>();
        await using var lockTransaction = await locked.Database.BeginTransactionAsync();
        await locked.Database.ExecuteSqlRawAsync("LOCK TABLE \"NativeEnumBulkRows\" IN ACCESS EXCLUSIVE MODE");
        await using var writer = sp.CreateAsyncScope();
        var db = writer.ServiceProvider.GetRequiredService<PostgresBulkContractContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '15s'");
        var sut = writer.ServiceProvider.GetRequiredService<IEntityBulkInserter<NativeEnumBulkRow>>();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entity = new NativeEnumBulkRow { Id = Guid.NewGuid(), State = TicketState.Open };

        var result = await sut.InsertAsync([entity], guard.Token);

        var error = result.Errors.OfType<EntityBulkInsertProviderError>().ShouldHaveSingleItem();
        error.Exception.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.QueryCanceled);
        guard.IsCancellationRequested.ShouldBeFalse();
        db.Database.CurrentTransaction.ShouldBeSameAs(transaction);
        (await ReadStatementTimeoutAsync(db)).ShouldBe("15s");

        await lockTransaction.RollbackAsync();
        (await sut.InsertAsync([entity])).ShouldBeSuccess();
        (await ReadStatementTimeoutAsync(db)).ShouldBe("15s");
        await transaction.CommitAsync();
    }, commandTimeout: 1);

    private Task WithPostgresBulkAsync(Func<IServiceProvider, Task> test, int commandTimeout = 30) =>
        this.WithBulkAsync<PostgresBulkContractContext>(services =>
        {
            services.AddEntityFrameworkBulkInserter<NativeEnumBulkRow, PostgresBulkContractContext>(
                new EntityBulkInsertOptions { CommandTimeout = commandTimeout });
            services.AddActiveEntity(c => c.For<NativeEnumBulkRow, Guid>().UseEntityFrameworkProvider<PostgresBulkContractContext>());
        }, test, o => o.MapEnum<TicketState>("bulk_ticket_state"));

    private static Task<string> ReadStatementTimeoutAsync(PostgresBulkContractContext db) =>
        db.Database.SqlQueryRaw<string>("SELECT current_setting('statement_timeout') AS \"Value\"").SingleAsync();

    /// <summary>Defines the values mapped to the native PostgreSQL enum.</summary>
    /// <example><code>var state = TicketState.Open;</code></example>
    public enum TicketState { Open, Closed }

    /// <summary>Represents a detached root with required and optional native enum columns.</summary>
    /// <example><code>var row = new NativeEnumBulkRow { Id = Guid.NewGuid(), State = TicketState.Open };</code></example>
    public sealed class NativeEnumBulkRow : ActiveEntity<NativeEnumBulkRow, Guid>
    {
        /// <summary>Gets or sets the ticket's current state.</summary>
        /// <example><code>row.State = TicketState.Closed;</code></example>
        public TicketState State { get; set; }

        /// <summary>Gets or sets the ticket's previous state when it has changed.</summary>
        /// <example><code>row.PreviousState = TicketState.Open;</code></example>
        public TicketState? PreviousState { get; set; }
    }

    /// <summary>Maps the PostgreSQL-only bulk insert model.</summary>
    /// <example><code>await using var db = new PostgresBulkContractContext(options);</code></example>
    public sealed class PostgresBulkContractContext(DbContextOptions<PostgresBulkContractContext> options) : DbContext(options)
    {
        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var row = builder.Entity<NativeEnumBulkRow>();
            row.ToTable("NativeEnumBulkRows");
            row.Ignore(r => r.DomainEvents);
            row.Property(r => r.Id).ValueGeneratedNever();
        }
    }
}

/// <summary>Runs the relational bulk insert contract on a temporary SQLite database.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqliteRelationalEntityBulkInsertProviderTests</code></example>
public sealed class SqliteRelationalEntityBulkInsertProviderTests()
    : RelationalEntityBulkInsertProviderTests("Sqlite");
