// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Logging;

using System.Collections.Concurrent;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Verifies log entry search and hosted maintenance admission.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~LogEntrySearchTests</code></example>
public class LogEntrySearchTests
{
    /// <summary>Standalone consumers can still submit and read requests in FIFO order.</summary>
    /// <example><code>dotnet test --filter MaintenanceQueue_StandaloneConsumer_PreservesLegacyFifo</code></example>
    [Fact]
    public void MaintenanceQueue_StandaloneConsumer_PreservesLegacyFifo()
    {
        var sut = new LogEntryMaintenanceQueue();
        var cutoff = DateTimeOffset.UtcNow;
        var delay = TimeSpan.FromSeconds(1);

        sut.Enqueue(cutoff, true, 10, delay);
        sut.Enqueue(cutoff.AddDays(-1), false, 20, TimeSpan.Zero);

        sut.TryDequeue(out var first).ShouldBeTrue();
        first.ShouldBe((cutoff, true, 10, delay));
        sut.TryDequeue(out var second).ShouldBeTrue();
        second.ShouldBe((cutoff.AddDays(-1), false, 20, TimeSpan.Zero));
        sut.TryDequeue(out _).ShouldBeFalse();
        LogEntryMaintenanceQueue.CreateForHostedWorker().TryEnqueue(cutoff, true, 10, delay).IsFailure.ShouldBeTrue();
    }

    /// <summary>Scheduled maintenance logs an archive failure and deletes eligible archived rows under the same operation.</summary>
    /// <example><code>dotnet test --filter Maintenance_ArchiveFails_DeletesArchivedRowsAndRecordsPartialOutcome</code></example>
    [Fact]
    public async Task Maintenance_ArchiveFails_DeletesArchivedRowsAndRecordsPartialOutcome()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<LogContext>().UseSqlite(connection).Options;
        await using var context = new LogContext(options);
        await context.Database.EnsureCreatedAsync();
        var old = DateTimeOffset.UtcNow.AddDays(-30);
        context.LogEntries.AddRange(
            new LogEntry { Id = 1, Message = "already archived", TimeStamp = old, IsArchived = true },
            new LogEntry { Id = 2, Message = "active", TimeStamp = old, IsArchived = false });
        await context.SaveChangesAsync();
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER RejectArchive BEFORE UPDATE OF IsArchived ON __Logging_LogEntries
            BEGIN SELECT RAISE(ABORT, 'archive failed'); END;
            """);
        await using var services = new ServiceCollection().AddScoped(_ => new LogContext(options)).BuildServiceProvider();
        using var started = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var logger = new MaintenanceLogger();
        using var sut = new LogEntryMaintenanceService<LogContext>(logger, services, LogEntryMaintenanceQueue.CreateForHostedWorker(), lifetime,
            new() { CleanupInterval = TimeSpan.FromMilliseconds(20), StartupDelay = TimeSpan.Zero, CleanupArchiveOlderThanDays = 1, CleanupDeleteOlderThanDays = 1 });

        await sut.StartAsync(default);
        started.Cancel();
        while (sut.GetWorkSnapshot().Recent.Count == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), timeout.Token);
        }

        await sut.StopAsync(timeout.Token);
        var work = sut.GetWorkSnapshot().Recent.First(item => item.Outcome == BackgroundWorkOutcome.Partial);
        logger.Errors.ShouldContain(error => error.CorrelationId == work.CorrelationId &&
            error.Exception.Message.Contains("archive failed", StringComparison.Ordinal));
        CorrelationId.IsValid(work.CorrelationId).ShouldBeTrue();
        var remaining = await context.LogEntries.AsNoTracking().ToListAsync(timeout.Token);
        remaining.ShouldHaveSingleItem().Id.ShouldBe(2);
    }

    /// <summary>Admits a purge in one slot and rejects submissions when the waiting queue is full.</summary>
    /// <example><code>dotnet test --filter Maintenance_FullQueue_RejectsAdditionalRequests</code></example>
    [Fact]
    public async Task Maintenance_FullQueue_RejectsAdditionalRequests()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var started = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var queue = new LogEntryMaintenanceQueue();
        using var sut = new LogEntryMaintenanceService<LogContext>(
            NullLogger<LogEntryMaintenanceService<LogContext>>.Instance, services, queue, lifetime,
            new() { QueueCapacity = 1, StartupDelay = TimeSpan.FromMinutes(1) });
        var cutoff = DateTimeOffset.UtcNow;
        await sut.StartAsync(default);
        started.Cancel();

        while (!sut.GetStatus().IsRunning)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        var purge = queue.TryEnqueuePurge(cutoff, 1000, TimeSpan.Zero);
        purge.IsSuccess.ShouldBeTrue();
        while (sut.GetWorkSnapshot().Active is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        var pending = queue.TryEnqueue(cutoff, true, 1000, TimeSpan.Zero);
        var rejected = queue.TryEnqueue(cutoff, false, 1000, TimeSpan.Zero);

        sut.GetWorkSnapshot().Active.OperationName.ShouldBe("purge-log-entries");
        pending.IsSuccess.ShouldBeTrue();
        rejected.Errors.ShouldContain(error => error is ServiceUnavailableError);
        await sut.StopAsync(timeout.Token);
        (await purge.Value.Completion.WaitAsync(timeout.Token)).IsFailure.ShouldBeTrue();
        (await pending.Value.Completion.WaitAsync(timeout.Token)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task SearchAsync_FilteredPage_ExcludesArchivesAndPayloadsWhilePreservingTotal()
    {
        await using var context = CreateContext();
        context.LogEntries.AddRange(
            new LogEntry { Id = 1, Message = "first", Level = "Error", IsArchived = null, LogEventsJson = "{\"private\":true}" },
            new LogEntry { Id = 2, Message = "second", Level = "Error", IsArchived = false, LogEventsJson = "{\"private\":true}" },
            new LogEntry { Id = 3, Message = "archived", Level = "Error", IsArchived = true },
            new LogEntry { Id = 4, Message = "other", Level = "Information" });
        await context.SaveChangesAsync();
        var filter = new FilterModel
        {
            Page = 2, PageSize = 1,
            Filters = [new("Level", FilterOperator.Equal, "Error")],
            Orderings = [new() { Field = "Id" }]
        };
        var sut = CreateService(context);

        var result = await sut.SearchAsync(filter);

        result.IsSuccess.ShouldBeTrue();
        result.TotalCount.ShouldBe(2);
        result.CurrentPage.ShouldBe(2);
        result.PageSize.ShouldBe(1);
        result.Value.Single().Message.ShouldBe("second");
        result.Value.Single().LogEvents.ShouldBeEmpty();
        filter.Page.ShouldBe(2);
        filter.PageSize.ShouldBe(1);
    }

    [Fact]
    public async Task SearchAsync_StringComparison_ReturnsMatchingEntries()
    {
        await using var context = CreateContext();
        context.LogEntries.AddRange(
            new LogEntry { Id = 1, Message = "Alpha" },
            new LogEntry { Id = 2, Message = "Bravo" },
            new LogEntry { Id = 3, Message = "Charlie" });
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        var result = await sut.SearchAsync(new FilterModel
        {
            Filters = [new("Message", FilterOperator.GreaterThan, "Bravo")]
        });

        result.IsSuccess.ShouldBeTrue();
        result.TotalCount.ShouldBe(1);
        result.Value.Single().Message.ShouldBe("Charlie");
    }

    [Theory]
    [InlineData("Unknown", FilterOperator.Equal, "value")]
    [InlineData("LogEvents", FilterOperator.IsNull, null)]
    [InlineData("Message", FilterOperator.Any, "value")]
    public async Task SearchAsync_InvalidCriteria_ReturnsValidationFailure(string field, FilterOperator operation, string value)
    {
        await using var context = CreateContext();
        var sut = CreateService(context);

        var result = await sut.SearchAsync(new FilterModel { Filters = [new(field, operation, value)] });

        result.IsFailure.ShouldBeTrue();
        result.Errors.ShouldContain(error => error is ValidationError);
    }

    [Fact]
    public async Task SearchAsync_NullFilter_ReturnsDefaultEmptyPage()
    {
        await using var context = CreateContext();
        var sut = CreateService(context);

        var result = await sut.SearchAsync(null);

        result.IsSuccess.ShouldBeTrue();
        result.CurrentPage.ShouldBe(1);
        result.PageSize.ShouldBe(50);
        result.TotalCount.ShouldBe(0);
        result.Value.ShouldBeEmpty();
    }

    [Fact]
    public async Task SearchAsync_PageBeyondMatches_ReturnsEmptyPageWithTotal()
    {
        await using var context = CreateContext();
        context.LogEntries.Add(new LogEntry { Message = "entry" });
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        var result = await sut.SearchAsync(new FilterModel { Page = 2, PageSize = 1 });

        result.IsSuccess.ShouldBeTrue();
        result.TotalCount.ShouldBe(1);
        result.CurrentPage.ShouldBe(2);
        result.Value.ShouldBeEmpty();
    }

    private static LogContext CreateContext() => new(new DbContextOptionsBuilder<LogContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static LogEntryService<LogContext> CreateService(LogContext context) => new(
        NullLogger<LogEntryService<LogContext>>.Instance, context, new LogEntryMaintenanceQueue());

    private sealed class LogContext(DbContextOptions<LogContext> options) : DbContext(options), ILoggingContext
    {
        public DbSet<LogEntry> LogEntries { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<LogEntry>().Property(entry => entry.TimeStamp)
                .HasConversion(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
    }

    private sealed class MaintenanceLogger : ILogger<LogEntryMaintenanceService<LogContext>>
    {
        /// <summary>Captures the exception and correlation of each maintenance error.</summary>
        public readonly ConcurrentQueue<(string CorrelationId, Exception Exception)> Errors = new();

        IDisposable ILogger.BeginScope<TState>(TState state) => null;

        bool ILogger.IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                this.Errors.Enqueue((CorrelationId.Current, exception));
            }
        }
    }
}
