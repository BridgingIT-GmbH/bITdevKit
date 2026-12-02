namespace BridgingIT.DevKit.Application.Benchmarks;

using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Infrastructure.Notifications;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Testcontainers.MsSql;

/// <summary>Qualifies the shared EF Core outbox against a retained SQL Server backlog.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --notification-outbox-qualification</code></example>
public static class NotificationOutboxQualification
{
    /// <summary>Drains a mixed backlog with competing hosted workers and reports measurements.</summary>
    /// <example><code>await NotificationOutboxQualification.RunAsync();</code></example>
    public static async Task<int> RunAsync()
    {
        const int activeCount = 1_000;
        const int retainedCount = 100_000;
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = budget.Token;
        var supplied = Environment.GetEnvironmentVariable("BDK_NOTIFICATION_BENCH_SQL_CONNECTION");
        await using var container = string.IsNullOrWhiteSpace(supplied)
            ? new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build()
            : null;
        if (container is not null) await container.StartAsync(ct);
        var connection = new SqlConnectionStringBuilder(container?.GetConnectionString() ?? supplied)
        {
            InitialCatalog = "NotificationQualification_" + Guid.NewGuid().ToString("N")
        }.ConnectionString;
        var measurements = new OutboxMeasurements();
        var calls = new CommandCounter();
        using var first = CreateHost(connection, measurements, calls);
        using var second = CreateHost(connection, measurements, calls);

        await using var scope = first.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<QualificationContext>();
        try
        {
            await context.Database.EnsureCreatedAsync(ct);
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [__Notifications_Outbox]
                    ([Id], [TypeKey], [PayloadVersion], [DeliveryKey], [Fingerprint], [Revision], [State],
                     [QueuedAt], [NextAttemptAt], [AttemptCount], [AttemptsInCycle], [CompletedAt], [ArchivedAt], [Payload], [BinaryParts])
                SELECT TOP ({retainedCount}) NEWID(), 'print', 1, 'print:1', REPLICATE('0', 64), NEWID(), 2,
                    1700000000000 + ROW_NUMBER() OVER (ORDER BY a.object_id, b.object_id),
                    1700000000000, 1, 1, 1700000001000,
                    CASE WHEN ROW_NUMBER() OVER (ORDER BY a.object_id, b.object_id) > 250 THEN 1700000002000 END, 0x7B7D, 0x
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
                """, ct);

            var email = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
            var print = scope.ServiceProvider.GetRequiredService<INotificationService<PrintNotification>>();
            var sms = scope.ServiceProvider.GetRequiredService<INotificationService<SmsNotification>>();
            var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
            var emailIds = new HashSet<Guid>();
            var workIds = new List<Guid>(activeCount);
            for (var index = 0; index < activeCount; index++)
            {
                var id = Guid.NewGuid();
                workIds.Add(id);
                if (index % 3 == 0) emailIds.Add(id);
                var result = (index % 3) switch
                {
                    0 => await email.QueueAsync(EmailMessage.Create().Id(id).To("recipient@example.com").TextBody("Ready").Build(), ct),
                    1 => await print.QueueAsync(new PrintNotification(id), ct),
                    _ => await sms.QueueAsync(new SmsNotification(id), ct)
                };
                if (result.IsFailure) throw new InvalidOperationException("Qualification admission failed.");
            }

            // Seed an abandoned, unstarted claim to prove it is picked up by a fresh worker.
            var abandoned = await store.FindAsync(workIds[1], ct);
            abandoned.State = NotificationDeliveryState.Leased;
            abandoned.LeaseToken = Guid.NewGuid();
            abandoned.LeaseExpiresAt = (await store.UtcNowAsync(ct)).AddMilliseconds(10);
            if (!await store.TryWriteAsync(abandoned, abandoned.Revision, null, ct))
                throw new InvalidOperationException("Unable to seed an expired claim.");

            await WritePlanAsync(connection, ct);
            var initialCalls = calls.Count;
            var stopwatch = Stopwatch.StartNew();
            await first.StartAsync(ct);
            await second.StartAsync(ct);
            try
            {
                while (await store.CountAsync(new(State: NotificationDeliveryState.Accepted, From: DateTimeOffset.FromUnixTimeMilliseconds(1750000000000)), ct) < activeCount)
                {
                    var history = await store.SearchAsync(new(Archived: null, Limit: 51), ct);
                    if (history.Count > 51) throw new InvalidOperationException("History selection exceeded its limit.");
                    var cursor = history[^1];
                    _ = await store.SearchAsync(new(TypeKey: "print", Archived: null, Before: cursor.QueuedAt, BeforeId: cursor.Id, Limit: 50), ct);
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
                }
            }
            finally
            {
                await second.StopAsync(CancellationToken.None);
                await first.StopAsync(CancellationToken.None);
            }

            stopwatch.Stop();
            if (measurements.Attempts.Any(entry => entry.Value != 1) ||
                measurements.EmailHandoffs.Count != emailIds.Count || measurements.EmailHandoffs.Any(entry => entry.Value != 1) ||
                measurements.Attempts.Keys.Select(key => key.Id).Distinct().Count() != activeCount - emailIds.Count ||
                await store.TryWriteAsync(abandoned, abandoned.Revision, abandoned.LeaseToken, ct))
            {
                throw new InvalidOperationException("Qualification detected a duplicate attempt or accepted an obsolete token.");
            }

            Console.WriteLine($"SQL Server EF Core: {activeCount} notifications with {retainedCount} retained rows in {stopwatch.Elapsed.TotalSeconds:F2}s.");
            Console.WriteLine($"Drain rate: {activeCount / stopwatch.Elapsed.TotalSeconds:F1}/s. SQL commands: {calls.Count - initialCalls}.");
            Console.WriteLine($"Tracked attempts: {measurements.Attempts.Count + measurements.EmailHandoffs.Count}. Database read p95: {calls.GetReadLatencyP95():F2}ms.");
            Console.WriteLine($"Conditional outbox update p95: {calls.GetUpdateLatencyP95():F2}ms.");
            return 0;
        }
        finally
        {
            if (container is null) await context.Database.EnsureDeletedAsync(CancellationToken.None);
        }
    }

    private static IHost CreateHost(string connection, OutboxMeasurements measurements, CommandCounter calls)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(measurements);
        builder.Services.AddDbContext<QualificationContext>(options => options.UseSqlServer(connection)
            .AddInterceptors(calls));
        builder.Services.AddNotifications(null, notifications => notifications
            .WithEntityFrameworkOutbox<QualificationContext>(options =>
            {
                options.Interval = TimeSpan.FromMilliseconds(100);
                options.RetryDelay = TimeSpan.FromMilliseconds(200);
                options.ArchiveAfter = TimeSpan.FromDays(90);
            })
            .AddEmail(email => email.WithSmtpClient(services =>
            {
                var client = new FakeSmtpClient(services.GetRequiredService<ILogger<FakeSmtpClient>>());
                client.MessageSent += (_, args) => measurements.EmailHandoffs.AddOrUpdate(args.Message.MessageId, 1, (_, count) => count + 1);
                return client;
            }).WithSmtpSettings(settings =>
            {
                settings.Host = "localhost";
                settings.Sender("Reservations", "reserve@example.com");
            }))
            .AddTransport<PrintNotification, ScriptedTransport<PrintNotification>>("print")
            .AddTransport<SmsNotification, ScriptedTransport<SmsNotification>>("sms"));
        return builder.Build();
    }

    private static async Task WritePlanAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var enable = new SqlCommand("SET SHOWPLAN_XML ON", connection);
        await enable.ExecuteNonQueryAsync(ct);
        await using var query = new SqlCommand("""
            SELECT TOP (100) [Id]
            FROM [__Notifications_Outbox]
            WHERE [ArchivedAt] IS NULL AND [State] = 0
                AND [NextAttemptAt] <= DATEDIFF_BIG(MILLISECOND, '19700101', SYSUTCDATETIME())
                AND [DeliveryKey] IN ('email:1', 'print:1', 'sms:1')
                AND ([ExpiresAt] IS NULL OR [ExpiresAt] > DATEDIFF_BIG(MILLISECOND, '19700101', SYSUTCDATETIME()))
            ORDER BY [QueuedAt], [Id]
            """, connection);
        var plan = (string)await query.ExecuteScalarAsync(ct);
        var directory = Directory.CreateDirectory("BenchmarkDotNet.Artifacts");
        var path = Path.Combine(directory.FullName, "notification-outbox-fifo.sqlplan");
        await File.WriteAllTextAsync(path, plan, ct);
        Console.WriteLine($"Estimated SQL Server FIFO plan: {path}");
    }

    /// <summary>Contains one simulated print request.</summary>
    /// <example><code>var message = new PrintNotification(Guid.NewGuid());</code></example>
    public sealed record PrintNotification(Guid Id) : INotificationMessage;

    /// <summary>Contains one simulated text notification.</summary>
    /// <example><code>var message = new SmsNotification(Guid.NewGuid());</code></example>
    public sealed record SmsNotification(Guid Id) : INotificationMessage;

    /// <summary>Tracks invocation counts across the two hosts.</summary>
    /// <example><code>var measurements = new OutboxMeasurements();</code></example>
    public sealed class OutboxMeasurements
    {
        /// <summary>Counts invocations for each logical attempt.</summary>
        /// <example><code>var attempts = measurements.Attempts.Count;</code></example>
        public ConcurrentDictionary<(Guid Id, int Attempt), int> Attempts { get; } = new();

        /// <summary>Counts relay handoffs per persisted Internet Message-ID.</summary>
        /// <example><code>var offsets = measurements.EmailHandoffs.Count;</code></example>
        public ConcurrentDictionary<string, int> EmailHandoffs { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Provides deterministic transient failures and records adapter invocations.</summary>
    /// <example><code>notifications.AddTransport&lt;PrintNotification, ScriptedTransport&lt;PrintNotification&gt;&gt;("print");</code></example>
    public sealed class ScriptedTransport<T>(OutboxMeasurements measurements) : INotificationTransport<T> where T : class, INotificationMessage
    {
        /// <inheritdoc />
        public Task<NotificationDeliveryOutcome> SendAsync(T message, NotificationDeliveryContext context, CancellationToken cancellationToken)
        {
            measurements.Attempts.AddOrUpdate((context.MessageId, context.Attempt), 1, (_, count) => count + 1);
            return Task.FromResult(new NotificationDeliveryOutcome(
                context.Attempt == 1 && context.MessageId.ToByteArray()[0] % 7 == 0
                    ? NotificationTransportDisposition.Retryable : NotificationTransportDisposition.Accepted));
        }
    }

    /// <summary>Exposes the annotated outbox table used by the qualification.</summary>
    /// <example><code>services.AddDbContext&lt;QualificationContext&gt;(options => options.UseSqlServer(connection));</code></example>
    public sealed class QualificationContext(DbContextOptions<QualificationContext> options) : DbContext(options), INotificationOutboxContext
    {
        /// <inheritdoc />
        public DbSet<NotificationOutboxEntity> NotificationOutbox { get; set; }
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private readonly ConcurrentBag<double> readTimes = [];
        private readonly ConcurrentBag<double> updateTimes = [];
        private int count;

        public int Count => Volatile.Read(ref this.count);

        public double GetReadLatencyP95() => Percentile95(this.readTimes);

        public double GetUpdateLatencyP95() => Percentile95(this.updateTimes);

        private static double Percentile95(IEnumerable<double> observations)
        {
            var samples = observations.Order().ToArray();
            return samples.Length == 0 ? 0 : samples[(int)(samples.Length * 0.95)];
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.count);
            this.readTimes.Add(eventData.Duration.TotalMilliseconds);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.count);
            if (command.CommandText.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("[__Notifications_Outbox]", StringComparison.Ordinal))
            {
                this.updateTimes.Add(eventData.Duration.TotalMilliseconds);
            }

            return ValueTask.FromResult(result);
        }
    }
}
