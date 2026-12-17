// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests;

using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Runs the Requester transaction behavior against SQLite and observes delivery from a separate connection context.</summary>
/// <example><code>await tests.Transaction_PublishesOnlyCommittedWork("commit", 1, 1, 1);</code></example>
public class DeferredNotificationTransactionTests
{
    /// <summary>Compares attempts, stored rows and observed publications for each transaction outcome.</summary>
    /// <example><code>await tests.Transaction_PublishesOnlyCommittedWork("retry", 2, 1, 1);</code></example>
    [Theory]
    [InlineData("commit", 1, 1, 1)]
    [InlineData("failure", 1, 0, 0)]
    [InlineData("noRollback", 1, 0, 0)]
    [InlineData("retry", 2, 1, 1)]
    [InlineData("handlerRetry", 2, 1, 1)]
    [InlineData("interface", 1, 1, 1)]
    [InlineData("loggerFailure", 1, 1, 2)]
    [InlineData("nested", 1, 1, 2)]
    [InlineData("external", 1, 0, 0)]
    [InlineData("cancel", 1, 0, 0)]
    [InlineData("throw", 1, 1, 2)]
    [InlineData("reject", 1, 1, 2)]
    public async Task Transaction_PublishesOnlyCommittedWork(string operation, int attempts, int writes, int publications)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var caller = new CancellationTokenSource();
        var trace = new Trace(caller);
        var logger = Substitute.For<ILogger<DeferredNotificationContext>>();
        if (operation == "loggerFailure")
        {
            logger.When(x => x.Log(Arg.Any<LogLevel>(), Arg.Any<EventId>(), Arg.Any<Arg.AnyType>(),
                Arg.Any<Exception>(), Arg.Any<Func<Arg.AnyType, Exception, string>>()))
                .Do(_ => throw new InvalidOperationException("Logging unavailable."));
        }

        var services = new ServiceCollection().AddLogging().AddSingleton(trace).AddSingleton(logger);
        services.AddDbContext<Store>(o => o.UseSqlite(connection, sql =>
        {
            if (operation == "retry")
            {
                sql.ExecutionStrategy(dependencies => new RetryOnce(dependencies));
            }
        }));
        services.AddScoped(_ =>
        {
            var resolver = Substitute.For<IDbContextResolver>();
            resolver.Resolve("Store").Returns(_.GetRequiredService<Store>());
            return resolver;
        });
        var requester = services.AddRequester()
            .AddHandler<Save, int, SaveHandler>()
            .AddHandler<Inner, int, InnerHandler>()
            .WithBehavior(typeof(DatabaseTransactionPipelineBehavior<,>));
        if (operation == "handlerRetry")
        {
            requester.WithBehavior(typeof(RetryPipelineBehavior<,>));
        }

        services.AddNotifier().AddHandler<Saved, Subscriber>();
        await using var host = services.BuildServiceProvider();
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync();
        var sut = scope.ServiceProvider.GetRequiredService<IRequester>();
        await using var external = operation == "external" ? await db.Database.BeginTransactionAsync() : null;

        var request = new Save(operation);
        var result = operation == "noRollback"
            ? await sut.SendAsync(new Inner(true))
            : await sut.SendAsync(request, cancellationToken: caller.Token);

        if (external is not null)
        {
            await external.RollbackAsync();
        }

        result.IsSuccess.ShouldBe(writes > 0, string.Join(", ", result.Errors.Select(e => e.Message)));
        trace.Attempts.ShouldBe(attempts);
        (await db.Set<Row>().AsNoTracking().CountAsync()).ShouldBe(writes);
        trace.Observations.Count.ShouldBe(publications);
        trace.Observations.ShouldAllBe(o => o.Rows == 1 && !o.InTransaction && o.Attempt == attempts && !o.Cancelled);
        trace.EarlyDelivery.ShouldBeFalse();
        if (operation is "reject" or "throw" or "loggerFailure")
        {
            var entry = logger.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(ILogger.Log)).GetArguments();
            entry[0].ShouldBe(LogLevel.Error);
            var fields = ((IEnumerable<KeyValuePair<string, object>>)entry[2]).ToDictionary();
            fields["RequestId"].ShouldBe(request.RequestId.ToString());
            fields["NotificationType"].ShouldBe(typeof(Saved).FullName);
            fields["NotificationId"].ShouldBe(trace.FirstNotificationId);
            entry[2].ToString().ShouldNotContain("Subscriber failed.");
        }
    }

    /// <summary>Allows one transient failure so the transaction delegate runs again.</summary>
    /// <example><code>var strategy = new RetryOnce(dependencies);</code></example>
    public sealed class RetryOnce(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, 1, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }

    /// <summary>Shares observations across attempts and subscriber calls.</summary>
    /// <example><code>var trace = new Trace(caller);</code></example>
    public sealed class Trace(CancellationTokenSource caller)
    {
        /// <summary>Gets the token source cancelled by the first subscriber.</summary>
        /// <example><code>trace.Caller.Cancel();</code></example>
        public CancellationTokenSource Caller { get; } = caller;

        /// <summary>Identifies the first notification of the current attempt in the delivery log.</summary>
        /// <example><code>var id = trace.FirstNotificationId;</code></example>
        public Guid FirstNotificationId { get; set; }

        /// <summary>Gets or sets how often the request entered its handler.</summary>
        /// <example><code>trace.Attempts.ShouldBe(1);</code></example>
        public int Attempts { get; set; }

        /// <summary>Gets or sets whether dispatch started inside a handler.</summary>
        /// <example><code>trace.EarlyDelivery.ShouldBeFalse();</code></example>
        public bool EarlyDelivery { get; set; }

        /// <summary>Gets the committed rows, transaction and cancellation state seen at delivery.</summary>
        /// <example><code>var delivery = trace.Observations.Single();</code></example>
        public List<(int Rows, bool InTransaction, int Attempt, bool Cancelled)> Observations { get; } = [];
    }

    /// <summary>Identifies a persisted write by its attempt number.</summary>
    /// <example><code>var row = new Row { Id = 1 };</code></example>
    public sealed class Row
    {
        /// <summary>Gets or sets the primary key.</summary>
        /// <example><code>row.Id = 1;</code></example>
        public int Id { get; set; }
    }

    /// <summary>Supplies the SQLite model shared by the writer and a separate reader.</summary>
    /// <example><code>await using var reader = new Store(options);</code></example>
    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) => builder.Entity<Row>();
    }

    /// <summary>Selects the outer transaction scenario.</summary>
    /// <example><code>var request = new Save("retry");</code></example>
    public sealed class Save(string operation) : RequestBase<int>
    {
        /// <summary>Gets the selected scenario.</summary>
        /// <example><code>var mode = request.Operation;</code></example>
        public string Operation { get; } = operation;
    }

    /// <summary>Exercises nested transaction reuse and failed results.</summary>
    /// <example><code>await requester.SendAsync(new Inner(false));</code></example>
    public sealed class Inner(bool fail) : RequestBase<int>
    {
        /// <summary>Gets whether the handler should return a failure.</summary>
        /// <example><code>var fail = request.Fail;</code></example>
        public bool Fail { get; } = fail;
    }

    /// <summary>Identifies which attempt queued a notification.</summary>
    /// <example><code>var change = new Saved(1, "commit");</code></example>
    public sealed class Saved(int attempt, string mode) : NotificationBase
    {
        /// <summary>Gets the originating attempt number.</summary>
        /// <example><code>var number = change.Attempt;</code></example>
        public int Attempt { get; } = attempt;

        /// <summary>Gets the subscriber outcome requested by this scenario.</summary>
        /// <example><code>var mode = change.Mode;</code></example>
        public string Mode { get; } = mode;
    }

    /// <summary>Schedules a notification before finishing the selected write.</summary>
    /// <example><code>builder.AddHandler&lt;Save, int, SaveHandler&gt;();</code></example>
    [HandlerDatabaseTransaction(DatabaseTransactionIsolationLevel.Serializable, contextName: "Store")]
    [HandlerRetry(1, 1)]
    public sealed class SaveHandler(Store store, Trace trace, INotifier notifier, IRequester requester) : RequestHandlerBase<Save, int>
    {
        protected override async Task<Result<int>> HandleAsync(Save request, SendOptions options, CancellationToken cancellationToken)
        {
            trace.Attempts++;
            var notification = new Saved(trace.Attempts, request.Operation);
            trace.FirstNotificationId = notification.NotificationId;
            var publication = new PublishOptions { HandleExceptionsAsResultError = false };
            var scheduled = request.Operation == "interface"
                ? await notifier.PublishAfterCommitAsync<INotification>(notification, publication, cancellationToken)
                : await notifier.PublishAfterCommitAsync(notification, publication, cancellationToken);
            if (scheduled.IsFailure)
            {
                return Result<int>.Failure("Scheduling rejected.");
            }

            if (request.Operation == "handlerRetry" && trace.Attempts == 1)
            {
                throw new TimeoutException();
            }

            // A retry reuses this DbContext. Give each attempted row a distinct, client-assigned key.
            store.Add(new Row { Id = trace.Attempts });
            await store.SaveChangesAsync(cancellationToken);
            if (request.Operation == "nested")
            {
                var nested = await requester.SendAsync(new Inner(false), cancellationToken: cancellationToken);
                trace.EarlyDelivery = trace.Observations.Count != 0;
                return nested;
            }

            if (request.Operation is "reject" or "throw" or "loggerFailure")
            {
                await notifier.PublishAfterCommitAsync(new Saved(trace.Attempts, "second"), cancellationToken: cancellationToken);
            }

            if (request.Operation == "retry" && trace.Attempts == 1)
            {
                throw new TimeoutException();
            }

            if (request.Operation == "cancel")
            {
                trace.Caller.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return request.Operation == "failure" ? Result<int>.Failure("Rejected") : Result<int>.Success(1);
        }
    }

    /// <summary>Schedules a second notification in the current transaction.</summary>
    /// <example><code>builder.AddHandler&lt;Inner, int, InnerHandler&gt;();</code></example>
    [HandlerDatabaseTransaction(DatabaseTransactionIsolationLevel.Serializable, rollbackOnFailure: false, contextName: "Store")]
    public sealed class InnerHandler(INotifier notifier, Trace trace) : RequestHandlerBase<Inner, int>
    {
        protected override async Task<Result<int>> HandleAsync(Inner request, SendOptions options, CancellationToken cancellationToken)
        {
            if (request.Fail)
            {
                trace.Attempts++;
            }

            var result = await notifier.PublishAfterCommitAsync(new Saved(trace.Attempts, "inner"), cancellationToken: cancellationToken);
            return request.Fail || result.IsFailure ? Result<int>.Failure("Failed") : Result<int>.Success(1);
        }
    }

    /// <summary>Reads committed state and optionally simulates delivery failure.</summary>
    /// <example><code>services.AddNotifier().AddHandler&lt;Saved, Subscriber&gt;();</code></example>
    public sealed class Subscriber(Store store, DbContextOptions<Store> storeOptions, Trace trace) : NotificationHandlerBase<Saved>
    {
        protected override async Task<Result> HandleAsync(Saved notification, PublishOptions options, CancellationToken cancellationToken)
        {
            trace.Caller.Cancel();
            await using var reader = new Store(storeOptions);
            trace.Observations.Add((await reader.Set<Row>().CountAsync(cancellationToken),
                store.Database.CurrentTransaction is not null, notification.Attempt, cancellationToken.IsCancellationRequested));
            return notification.Mode switch
            {
                "throw" => throw new TimeoutException(),
                "reject" or "loggerFailure" => Result.Failure("Subscriber failed."),
                _ => Result.Success()
            };
        }
    }
}
