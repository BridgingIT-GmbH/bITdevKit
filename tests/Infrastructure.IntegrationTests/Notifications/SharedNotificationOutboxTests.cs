namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.Notifications;

using System.Collections.Concurrent;
using System.Data.Common;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.Durable;
using BridgingIT.DevKit.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Xunit;

/// <summary>Verifies durable persistence and delivery across the supported outbox stores.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SharedNotificationOutboxTests</code></example>
public class SharedNotificationOutboxTests
{
    /// <summary>Verifies metadata probes and admissions wait for the applicable database readiness signal.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~OutboxReadiness_BlocksReadsAndAdmissions</code></example>
    [Theory]
    [InlineData(false, nameof(NotificationsContext))]
    [InlineData(true, "notifications-db")]
    public async Task OutboxReadiness_BlocksReadsAndAdmissions(bool liteDb, string databaseName)
    {
        var readiness = new DatabaseReadyService();
        readiness.SetReady("unrelated-db");
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(new CancellationToken(canceled: true));
        await using var environment = await CreateEnvironmentAsync(liteDb, services =>
        {
            services.AddSingleton(lifetime);
            services.AddSingleton<IDatabaseReadyService>(readiness);
        }, databaseReadyName: databaseName);
        await using var scope = environment.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var health = environment.Services.GetRequiredService<HealthCheckService>();
        var message = new PrintMessage(Guid.NewGuid(), "Reservation");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var worker = environment.Services.GetRequiredService<NotificationOutboxService>();

        await worker.StartAsync(ct);
        try
        {
            while (worker.GetStatus().ActiveWorkCount == 0) await Task.Delay(20, ct);
            worker.Wake();
            worker.GetStatus().QueueDepth.ShouldBe(0);
            worker.GetStatus().LastWorkFinishedAt.ShouldBeNull();

            await Should.ThrowAsync<InvalidOperationException>(async () => await sut.FindAsync(message.Id, ct));
            (await service.QueueAsync(message, ct)).IsFailure.ShouldBeTrue();
            (await health.CheckHealthAsync(registration => registration.Name == "Notifications", ct))
                .Status.ShouldBe(HealthStatus.Unhealthy);

            readiness.SetReady(databaseName);
            while (worker.GetStatus().LastWorkFinishedAt is null) await Task.Delay(20, ct);
            (await sut.FindAsync(message.Id, ct)).ShouldBeNull();
            (await service.QueueAsync(message, ct)).IsSuccess.ShouldBeTrue();
            await WaitForAsync(service, message.Id, NotificationDeliveryState.Accepted, ct);
            (await health.CheckHealthAsync(registration => registration.Name == "Notifications", ct))
                .Status.ShouldBe(HealthStatus.Healthy);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies an empty durable outbox passes the Notifications check alongside the transports.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~OutboxHealth_EmptyStore_IsHealthy</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxHealth_EmptyStore_IsHealthy(bool liteDb)
    {
        await using var environment = await CreateEnvironmentAsync(liteDb);
        var sut = environment.Services.GetRequiredService<HealthCheckService>();

        var report = await sut.CheckHealthAsync(registration => registration.Name == "Notifications");

        var result = report.Entries["Notifications"];
        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Data["outbox.status"].ShouldBe("Healthy");
        result.Data["email"].ShouldBe("Healthy");
        result.Data["print"].ShouldBe("Configured");
    }

    /// <summary>Verifies the readiness check detects a missing relational outbox table.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~OutboxHealth_MissingSchema_IsUnhealthy</code></example>
    [Fact]
    public async Task OutboxHealth_MissingSchema_IsUnhealthy()
    {
        await using var environment = await CreateEnvironmentAsync(false);
        await using var scope = environment.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotificationsContext>().Database.EnsureDeletedAsync();
        var sut = environment.Services.GetRequiredService<HealthCheckService>();

        var report = await sut.CheckHealthAsync(registration => registration.Name == "Notifications");

        var result = report.Entries["Notifications"];
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Data["outbox.status"].ShouldBe("Unhealthy");
        result.Data["email"].ShouldBe("Healthy");
        result.Exception.ShouldBeNull();
    }

    /// <summary>Verifies each durable provider includes a restored boundary row and excludes an ordinary cursor row.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~OutboxHistory_RestoresInclusiveBoundary</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxHistory_RestoresInclusiveBoundary(bool liteDb)
    {
        await using var environment = await CreateEnvironmentAsync(liteDb);
        await using var scope = environment.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var print = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var ct = CancellationToken.None;
        for (var index = 0; index < 3; index++)
        {
            (await print.QueueAsync(new PrintMessage(Guid.NewGuid(), "Reservation"), ct)).IsSuccess.ShouldBeTrue();
        }

        var retained = await sut.SearchAsync(new(), ct);
        retained.Count.ShouldBe(3);
        var boundary = retained[1];
        var cursor = new NotificationOutboxQuery(Before: boundary.QueuedAt, BeforeId: boundary.Id);
        var restored = await sut.SearchAsync(cursor with { IncludeBefore = true }, ct);
        var continued = await sut.SearchAsync(cursor, ct);

        restored.Select(row => row.Id).ShouldBe([boundary.Id, retained[2].Id]);
        continued.Select(row => row.Id).ShouldBe([retained[2].Id]);
    }

    /// <summary>Verifies that content shares one row while operational reads project only metadata.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Store_EfCore_KeepsContentOnOneRow</code></example>
    [Fact]
    public async Task Store_EfCore_KeepsContentOnOneRow()
    {
        var commands = new SqlReader();
        await using var environment = await CreateEnvironmentAsync(false,
            services => services.ConfigureDbContext<NotificationsContext>(options => options.AddInterceptors(commands)));
        await using var scope = environment.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationsContext>();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var email = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var ct = CancellationToken.None;

        context.Model.GetRelationalModel().Tables.Select(table => table.Name).ShouldBe(["__Notifications_Outbox"]);
        typeof(NotificationOutboxEntity).BaseType.ShouldBe(typeof(object));
        context.Model.FindEntityType(typeof(NotificationOutboxRecord)).ShouldBeNull();
        context.Model.FindEntityType(typeof(NotificationOutboxEntity))
            .FindComplexProperty(nameof(NotificationOutboxEntity.Content)).ShouldNotBeNull();
        var message = EmailMessage.Create().To("person@example.com").TextBody("Ready")
            .AddAttachment("first.bin", [0, 255])
            .AddAttachment("empty.bin", [])
            .AddAttachment("last.bin", [3, 4, 5]).Build();
        var receipt = await email.QueueAsync(message, ct);
        receipt.IsSuccess.ShouldBeTrue();
        var id = receipt.Value.MessageId;

        commands.Reads.Clear();
        var row = await sut.FindAsync(id, ct);
        row.GetType().ShouldBe(typeof(NotificationOutboxRecord));
        row.Id.ShouldBe(id);
        (await sut.SelectDueAsync(["email:1"], 10, ct)).ShouldHaveSingleItem();
        (await sut.SearchAsync(new(), ct)).ShouldHaveSingleItem();
        (await sut.SelectMaintenanceAsync(NotificationMaintenanceKind.Expire, row.QueuedAt, 10, ct)).ShouldBeEmpty();
        var metadataReads = commands.Reads.Where(sql => sql.Contains("FROM \"__Notifications_Outbox\"", StringComparison.Ordinal)).ToArray();
        metadataReads.Length.ShouldBe(4);
        metadataReads.ShouldAllBe(sql => !sql.Contains("\"Payload\"", StringComparison.Ordinal) &&
            !sql.Contains("\"BinaryParts\"", StringComparison.Ordinal));

        commands.Reads.Clear();
        var payload = await sut.LoadPayloadAsync(id, ct);
        payload.Data.ShouldNotBeEmpty();
        payload.Parts.Count.ShouldBe(3);
        payload.Parts[0].ShouldBe([0, 255]);
        payload.Parts[1].ShouldBeEmpty();
        payload.Parts[2].ShouldBe([3, 4, 5]);
        var payloadQuery = commands.Reads.ShouldHaveSingleItem();
        payloadQuery.ShouldContain("\"Payload\"");
        payloadQuery.ShouldContain("\"BinaryParts\"");

        byte[] truncated = [4, 0, 0, 0, 7];
        await context.NotificationOutbox.Where(item => item.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Content.BinaryParts, truncated), ct);
        await Should.ThrowAsync<InvalidDataException>(() => sut.LoadPayloadAsync(id, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_DeduplicatesConcurrentSubmissionsAndPaginatesAcrossTypes(bool liteDb)
    {
        await using var environment = await CreateEnvironmentAsync(liteDb);
        await using var scope = environment.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var ct = CancellationToken.None;
        var id = Guid.NewGuid();
        var print = new PrintMessage(id, "label");
        var receipts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => sut.QueueAsync(print, ct)));

        receipts.ShouldAllBe(result => result.IsSuccess);
        receipts.Select(result => result.Value).Distinct().Count().ShouldBe(1);
        (await sut.QueueAsync(print with { Label = "other" }, ct)).Errors.ShouldContain(error => error is ConflictError);

        var email = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var mail = EmailMessage.Create().To("person@example.com").TextBody("Ready").Build();
        var emailReceipt = await email.QueueAsync(mail, ct);
        emailReceipt.IsSuccess.ShouldBeTrue();
        (await sut.GetStatusAsync(emailReceipt.Value.MessageId, ct)).Errors.ShouldContain(error => error is NotFoundError);
        (await store.CountAsync(new(), ct)).ShouldBe(2);
        var now = await store.UtcNowAsync(ct);
        var summary = new NotificationOutboxQuery(TypeKey: "print", From: now.AddMinutes(-1), Until: now.AddMinutes(1), Summary: "abe");
        (await store.CountAsync(summary, ct)).ShouldBe(1);
        (await store.SearchAsync(summary, ct)).ShouldHaveSingleItem().Id.ShouldBe(id);

        var first = (await store.SearchAsync(new(Limit: 1), ct)).ShouldHaveSingleItem();
        var second = (await store.SearchAsync(new(Before: first.QueuedAt, BeforeId: first.Id, Limit: 1), ct)).ShouldHaveSingleItem();
        second.Id.ShouldNotBe(first.Id);
        var due = await store.SelectDueAsync(["email:1", "print:1"], 10, ct);
        due.Select(row => row.Id).ShouldBe([second.Id, first.Id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_EnforcesClaimOwnershipAndPurgesPayloadWithMetadata(bool liteDb)
    {
        await using var environment = await CreateEnvironmentAsync(liteDb);
        await using var scope = environment.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var operations = scope.ServiceProvider.GetRequiredService<NotificationOutboxOperations>();
        var ct = CancellationToken.None;
        var id = Guid.NewGuid();
        (await service.QueueAsync(new PrintMessage(id, "receipt"), ct)).IsSuccess.ShouldBeTrue();
        var row = await sut.FindAsync(id, ct);
        var competing = await sut.FindAsync(id, ct);
        var now = await sut.UtcNowAsync(ct);
        row.State = NotificationDeliveryState.Leased;
        var token = Guid.NewGuid();
        row.LeaseToken = token;
        row.LeaseExpiresAt = now.AddMinutes(1);

        (await sut.TryWriteAsync(row, row.Revision, null, ct)).ShouldBeTrue();
        (await sut.TryWriteAsync(competing, competing.Revision, null, ct)).ShouldBeFalse();
        (await service.CancelAsync(id, ct)).Errors.ShouldContain(error => error is ConflictError);
        row.AttemptStartedAt = now;
        row.AttemptCount++;
        (await sut.TryWriteAsync(row, row.Revision, token, ct)).ShouldBeTrue();
        (await sut.SelectDueAsync(["print:1"], 10, ct)).ShouldBeEmpty();

        NotificationOutboxOperations.Finish(row, NotificationDeliveryState.Accepted, now);
        (await sut.TryWriteAsync(row, row.Revision, token, ct)).ShouldBeTrue();
        (await sut.SelectMaintenanceAsync(NotificationMaintenanceKind.Archive, now, 10, ct)).ShouldHaveSingleItem();
        (await operations.ArchiveAsync(id, ct)).IsSuccess.ShouldBeTrue();
        (await service.QueueAsync(new PrintMessage(id, "receipt"), ct)).IsSuccess.ShouldBeTrue();
        (await operations.PurgeAsync(id, ct)).IsSuccess.ShouldBeTrue();
        (await sut.FindAsync(id, ct)).ShouldBeNull();
        (await sut.LoadPayloadAsync(id, ct)).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_SchedulesExpiresAndCancelsPendingNotifications(bool liteDb)
    {
        await using var environment = await CreateEnvironmentAsync(liteDb);
        await using var scope = environment.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var ct = CancellationToken.None;
        var now = await sut.UtcNowAsync(ct);
        var future = new PrintMessage(Guid.NewGuid(), "future");
        var expired = new PrintMessage(Guid.NewGuid(), "expired");
        var scheduled = now.AddHours(1);
        var deadline = now.AddHours(2);
        var receipt = await service.QueueAsync(future,
            new(scheduled.ToOffset(TimeSpan.FromHours(5.5)), deadline.ToOffset(TimeSpan.FromHours(-4))), ct);
        receipt.IsSuccess.ShouldBeTrue();
        receipt.Value.QueuedAtUtc.Offset.ShouldBe(TimeSpan.Zero);
        var row = await sut.FindAsync(future.Id, ct);
        row.NextAttemptAt.ShouldBe(scheduled);
        row.NextAttemptAt.Offset.ShouldBe(TimeSpan.Zero);
        row.ExpiresAt.ShouldBe(deadline);
        row.ExpiresAt.Value.Offset.ShouldBe(TimeSpan.Zero);
        var replay = await service.QueueAsync(future, new(scheduled, deadline), ct);
        replay.Value.ShouldBe(receipt.Value);
        (await service.QueueAsync(expired, new(ExpiresAtUtc: now.AddSeconds(-1)), ct)).IsSuccess.ShouldBeTrue();

        (await sut.SelectDueAsync(["print:1"], 10, ct)).ShouldBeEmpty();
        (await sut.SelectMaintenanceAsync(NotificationMaintenanceKind.Expire, now, 10, ct))
            .ShouldHaveSingleItem().Id.ShouldBe(expired.Id);
        (await service.CancelAsync(future.Id, ct)).IsSuccess.ShouldBeTrue();
        (await service.GetStatusAsync(future.Id, ct)).Value.State.ShouldBe(NotificationDeliveryState.Canceled);
    }

    /// <summary>Verifies startup and immediate delivery with plaintext and encrypted durable outboxes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Worker_ProcessesRecuperatedAndPostCommitWorkThroughSameHostedInstance</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Worker_ProcessesRecuperatedAndPostCommitWorkThroughSameHostedInstance(bool liteDb, bool encryptContent)
    {
        using var started = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var script = new PrintScript();
        await using var environment = await CreateEnvironmentAsync(liteDb, services =>
        {
            services.AddSingleton(lifetime);
            services.AddSingleton(script);
            services.AddSingleton<IEncryptionKeyProvider>(new DictionaryEncryptionKeyProvider("active",
                new Dictionary<string, byte[]> { ["active"] = EncryptionHelper.GenerateAesKey() }));
        }, options => options.EncryptContent = encryptContent);
        await using var scope = environment.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var smtp = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var email = EmailMessage.Create().To("reader@example.com").TextBody("Ready")
            .AddAttachment("receipt.pdf", [1, 2], "application/pdf").Build();
        var emailReceipt = await smtp.QueueAsync(email, ct);
        emailReceipt.IsSuccess.ShouldBeTrue();
        var payload = await store.LoadPayloadAsync(emailReceipt.Value.MessageId, ct);
        payload.Parts.ShouldHaveSingleItem().SequenceEqual(new byte[] { 1, 2 }).ShouldBe(!encryptContent);
        var print = new PrintMessage(Guid.NewGuid(), "before startup");
        (await service.QueueAsync(print, ct)).IsSuccess.ShouldBeTrue();
        script.Attempts.ShouldBeEmpty();
        var worker = environment.Services.GetRequiredService<NotificationOutboxService>();
        worker.ShouldBeSameAs(environment.Services.GetRequiredService<INotificationOutboxWakeup>());
        worker.ShouldBeSameAs(environment.Services.GetServices<IHostedService>().OfType<NotificationOutboxService>().Single());

        await worker.StartAsync(ct);
        started.Cancel();
        try
        {
            await WaitForAsync(smtp, emailReceipt.Value.MessageId, NotificationDeliveryState.Accepted, ct);
            await WaitForAsync(service, print.Id, NotificationDeliveryState.Accepted, ct);
            var held = new PrintMessage(Guid.NewGuid(), "unknown");
            (await service.QueueAsync(held, ct)).IsSuccess.ShouldBeTrue();
            await WaitForAsync(service, held.Id, NotificationDeliveryState.Unknown, ct);
            script.Attempts.ToArray().ShouldBe([print.Id, held.Id]);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies that each delivery and retry runs under the correlation ID captured at admission, even without an audit handoff.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Worker_DeferredDeliveryAndRetry_RestoreAdmissionCorrelation</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Worker_DeferredDeliveryAndRetry_RestoreAdmissionCorrelation(bool liteDb, bool auditing)
    {
        using var started = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var first = new PrintMessage(Guid.NewGuid(), "first");
        var second = new PrintMessage(Guid.NewGuid(), "second");
        var unscoped = new PrintMessage(Guid.NewGuid(), "unscoped");
        const string firstCorrelationId = "reservation-A";
        const string secondCorrelationId = "reservation-B";
        var observed = new ConcurrentQueue<(Guid MessageId, string CorrelationId)>();
        var script = new PrintScript
        {
            GetOutcome = context =>
            {
                observed.Enqueue((context.MessageId, CorrelationId.Current));
                return new(context.MessageId == first.Id && context.Attempt == 1
                    ? NotificationTransportDisposition.Retryable : NotificationTransportDisposition.Accepted);
            }
        };
        await using var environment = await CreateEnvironmentAsync(liteDb, services =>
        {
            services.AddSingleton(lifetime);
            services.AddSingleton(script);
            services.AddSingleton(TimeProvider.System);
            if (auditing) services.AddAuditing();
        }, policy =>
        {
            policy.Immediate = false;
            policy.Interval = TimeSpan.FromMilliseconds(50);
            policy.RetryDelay = TimeSpan.FromMilliseconds(100);
        });
        await using var scope = environment.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        using (scope.ServiceProvider.GetService<IAuditContext>()?.Suppress())
        {
            using (CorrelationId.BeginScope(firstCorrelationId)) (await service.QueueAsync(first, ct)).IsSuccess.ShouldBeTrue();
            using (CorrelationId.BeginScope(secondCorrelationId))
            {
                (await service.QueueAsync(first, ct)).IsSuccess.ShouldBeTrue();
                (await service.QueueAsync(second, ct)).IsSuccess.ShouldBeTrue();
            }

            using (CorrelationId.BeginScope(null)) (await service.QueueAsync(unscoped, ct)).IsSuccess.ShouldBeTrue();
        }

        var firstRecord = await store.FindAsync(first.Id, ct);
        var unscopedRecord = await store.FindAsync(unscoped.Id, ct);
        var sut = environment.Services.GetRequiredService<NotificationOutboxService>();
        await sut.StartAsync(ct);
        started.Cancel();
        try
        {
            await WaitForAsync(service, first.Id, NotificationDeliveryState.Accepted, ct);
            await WaitForAsync(service, second.Id, NotificationDeliveryState.Accepted, ct);
            await WaitForAsync(service, unscoped.Id, NotificationDeliveryState.Accepted, ct);

            firstRecord.CorrelationId.ShouldBe(firstCorrelationId);
            firstRecord.AuditHandoff.ShouldBeNull();
            CorrelationId.IsValid(unscopedRecord.CorrelationId).ShouldBeTrue();
            observed.Where(attempt => attempt.MessageId == first.Id).Select(attempt => attempt.CorrelationId)
                .ShouldBe([firstCorrelationId, firstCorrelationId]);
            observed.Single(attempt => attempt.MessageId == second.Id).CorrelationId.ShouldBe(secondCorrelationId);
            observed.Single(attempt => attempt.MessageId == unscoped.Id).CorrelationId.ShouldBe(unscopedRecord.CorrelationId);
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_RenewsTheLiveLeaseWhileTheTransportIsRunning(bool liteDb)
    {
        using var started = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var transportStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new PrintScript
        {
            OnSend = token =>
            {
                transportStarted.SetResult();
                return finishSend.Task.WaitAsync(token);
            }
        };
        await using var environment = await CreateEnvironmentAsync(liteDb, services =>
        {
            services.AddSingleton(lifetime);
            services.AddSingleton(script);
            services.AddSingleton(TimeProvider.System);
        }, policy => policy.LeaseDuration = TimeSpan.FromSeconds(1));
        await using var scope = environment.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var id = Guid.NewGuid();
        (await service.QueueAsync(new PrintMessage(id, "renew"), ct)).IsSuccess.ShouldBeTrue();
        var sut = environment.Services.GetRequiredService<NotificationOutboxService>();
        await sut.StartAsync(ct);
        started.Cancel();
        try
        {
            await transportStarted.Task.WaitAsync(ct);
            var original = await store.FindAsync(id, ct);
            NotificationOutboxRecord renewed;
            do
            {
                await Task.Delay(20, ct);
                renewed = await store.FindAsync(id, ct);
            }
            while (renewed.LeaseExpiresAt <= original.LeaseExpiresAt);

            renewed.LeaseToken.ShouldBe(original.LeaseToken);
            (await store.TryWriteAsync(renewed, renewed.Revision, Guid.NewGuid(), ct)).ShouldBeFalse();
            (await service.CancelAsync(id, ct)).Errors.ShouldContain(error => error is ConflictError);
            finishSend.SetResult();
            await WaitForAsync(service, id, NotificationDeliveryState.Accepted, ct);
            script.Attempts.ShouldHaveSingleItem().ShouldBe(id);
        }
        finally
        {
            finishSend.TrySetResult();
            await sut.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies that a retryable response preserves the provider scope of an earlier unknown outcome.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Worker_ScopeChangesAfterRetryableResponse_HoldsUnknown</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_ScopeChangesAfterRetryableResponse_HoldsUnknown(bool liteDb)
    {
        using var started = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var script = new PrintScript { Scope = "first-provider" };
        script.GetOutcome = context =>
        {
            if (context.Attempt == 1) return new(NotificationTransportDisposition.Unknown);
            if (context.Attempt == 2)
            {
                script.Scope = "second-provider";
                return new(NotificationTransportDisposition.Retryable);
            }

            return new(NotificationTransportDisposition.Accepted);
        };
        await using var environment = await CreateEnvironmentAsync(liteDb, services =>
        {
            services.AddSingleton(lifetime);
            services.AddSingleton(script);
            services.AddSingleton(TimeProvider.System);
        }, policy =>
        {
            policy.Interval = TimeSpan.FromMilliseconds(50);
            policy.RetryDelay = TimeSpan.FromMilliseconds(100);
        });
        await using var scope = environment.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var id = Guid.NewGuid();
        (await service.QueueAsync(new PrintMessage(id, "unknown"), ct)).IsSuccess.ShouldBeTrue();
        var sut = environment.Services.GetRequiredService<NotificationOutboxService>();
        await sut.StartAsync(ct);
        started.Cancel();
        try
        {
            var status = await WaitForAsync(service, id, current => current.CompletedAtUtc.HasValue, ct);

            status.State.ShouldBe(NotificationDeliveryState.Unknown);
            status.FailureCategory.ShouldBe("deduplication-scope-changed");
            script.Attempts.ToArray().ShouldBe([id, id]);
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies the final state after retrying a delivery with an unknown outcome.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Worker_RetryAfterUnknown_RequiresConfirmationToClearUncertainty</code></example>
    [Theory]
    [InlineData(false, NotificationTransportDisposition.Retryable, 2, NotificationDeliveryState.Unknown)]
    [InlineData(true, NotificationTransportDisposition.Retryable, 2, NotificationDeliveryState.Unknown)]
    [InlineData(false, NotificationTransportDisposition.PermanentFailure, 3, NotificationDeliveryState.Unknown)]
    [InlineData(true, NotificationTransportDisposition.PermanentFailure, 3, NotificationDeliveryState.Unknown)]
    [InlineData(false, NotificationTransportDisposition.Accepted, 3, NotificationDeliveryState.Accepted)]
    [InlineData(true, NotificationTransportDisposition.Accepted, 3, NotificationDeliveryState.Accepted)]
    public async Task Worker_RetryAfterUnknown_RequiresConfirmationToClearUncertainty(
        bool liteDb, NotificationTransportDisposition retryOutcome, int attemptLimit, NotificationDeliveryState expected)
    {
        using var started = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var script = new PrintScript
        {
            Scope = "first-provider",
            GetOutcome = context => new(context.Attempt == 1 ? NotificationTransportDisposition.Unknown : retryOutcome)
        };
        await using var environment = await CreateEnvironmentAsync(liteDb, services =>
        {
            services.AddSingleton(lifetime);
            services.AddSingleton(script);
            services.AddSingleton(TimeProvider.System);
        }, policy =>
        {
            policy.Interval = TimeSpan.FromMilliseconds(50);
            policy.RetryDelay = TimeSpan.FromMilliseconds(100);
            policy.MaxAttempts = attemptLimit;
        });
        await using var scope = environment.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var id = Guid.NewGuid();
        (await service.QueueAsync(new PrintMessage(id, "unknown"), ct)).IsSuccess.ShouldBeTrue();
        var sut = environment.Services.GetRequiredService<NotificationOutboxService>();
        await sut.StartAsync(ct);
        started.Cancel();
        try
        {
            var status = await WaitForAsync(service, id, current => current.CompletedAtUtc.HasValue, ct);

            status.State.ShouldBe(expected);
            script.Attempts.ToArray().ShouldBe([id, id]);
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies that canceling a scheduled retry preserves the unresolved notification for review.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CancelAsync_RetryAfterUnknown_HoldsUnknown</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelAsync_RetryAfterUnknown_HoldsUnknown(bool liteDb)
    {
        using var started = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var script = new PrintScript { Scope = "first-provider" };
        await using var environment = await CreateEnvironmentAsync(liteDb, services =>
        {
            services.AddSingleton(lifetime);
            services.AddSingleton(script);
        }, policy => policy.RetryDelay = TimeSpan.FromMinutes(1));
        await using var scope = environment.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var id = Guid.NewGuid();
        (await sut.QueueAsync(new PrintMessage(id, "unknown"), ct)).IsSuccess.ShouldBeTrue();
        var worker = environment.Services.GetRequiredService<NotificationOutboxService>();
        await worker.StartAsync(ct);
        started.Cancel();
        try
        {
            await WaitForAsync(sut, id, status => status.State == NotificationDeliveryState.Pending && status.AttemptCount == 1, ct);

            var result = await sut.CancelAsync(id, ct);
            var repeated = await sut.CancelAsync(id, ct);

            result.IsSuccess.ShouldBeTrue();
            repeated.IsSuccess.ShouldBeTrue();
            var status = (await sut.GetStatusAsync(id, ct)).Value;
            status.State.ShouldBe(NotificationDeliveryState.Unknown);
            status.NextAttemptAtUtc.ShouldBeNull();
            var now = await store.UtcNowAsync(ct);
            (await store.SelectMaintenanceAsync(NotificationMaintenanceKind.Archive, now, 10, ct)).ShouldBeEmpty();
            script.Attempts.ShouldHaveSingleItem().ShouldBe(id);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_ContinuesOtherTypesWhenATransportIgnoresCancellation()
    {
        using var started = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new PrintScript
        {
            OnSend = _ =>
            {
                entered.TrySetResult();
                return release.Task;
            }
        };
        await using var environment = await CreateEnvironmentAsync(false, services =>
        {
            services.AddSingleton(lifetime);
            services.AddSingleton(script);
        }, policy =>
        {
            policy.Interval = TimeSpan.FromMilliseconds(50);
            policy.AttemptTimeout = TimeSpan.FromMilliseconds(500);
        });
        await using var scope = environment.Services.CreateAsyncScope();
        var print = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var email = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var message = new PrintMessage(Guid.NewGuid(), "ignores cancellation");
        (await print.QueueAsync(message, ct)).IsSuccess.ShouldBeTrue();
        var sut = environment.Services.GetRequiredService<NotificationOutboxService>();
        await sut.StartAsync(ct);
        started.Cancel();
        try
        {
            await entered.Task.WaitAsync(ct);
            var mail = await email.QueueAsync(EmailMessage.Create().To("guest@example.com").TextBody("Ready").Build(), ct);
            mail.IsSuccess.ShouldBeTrue();

            await WaitForAsync(print, message.Id, NotificationDeliveryState.Unknown, ct);
            await WaitForAsync(email, mail.Value.MessageId, NotificationDeliveryState.Accepted, ct);
            (await print.GetStatusAsync(message.Id, ct)).Value.FailureCategory.ShouldBe("transport-timeout");
            release.Task.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult();
            await sut.StopAsync(CancellationToken.None);
        }
    }

    private static Task<NotificationStatus> WaitForAsync<T>(
        INotificationService<T> service, Guid id, NotificationDeliveryState state, CancellationToken ct)
        where T : class, INotificationMessage => WaitForAsync(service, id, status => status.State == state, ct);

    private static async Task<NotificationStatus> WaitForAsync<T>(
        INotificationService<T> service, Guid id, Func<NotificationStatus, bool> match, CancellationToken ct)
        where T : class, INotificationMessage
    {
        while (true)
        {
            var status = (await service.GetStatusAsync(id, ct)).Value;
            if (match(status)) return status;
            await Task.Delay(20, ct);
        }
    }

    private static async Task<TestEnvironment> CreateEnvironmentAsync(
        bool liteDb, Action<IServiceCollection> extra = null, Action<NotificationOutboxPolicy> policy = null,
        string databaseReadyName = null)
    {
        void ConfigurePolicy(NotificationOutboxPolicy options)
        {
            options.Immediate = true;
            options.Interval = TimeSpan.FromMinutes(1);
            policy?.Invoke(options);
        }

        if (liteDb)
        {
            var host = new LiteDbDurableTestHost(services =>
            {
                extra?.Invoke(services);
                Configure(services, builder => builder.WithLiteDbOutbox(configureOutbox: ConfigurePolicy, databaseReadyName: databaseReadyName));
            });
            return new(host.Services, host.DisposeAsync);
        }

        var directory = Directory.CreateTempSubdirectory("notification-outbox-");
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        extra?.Invoke(serviceCollection);
        serviceCollection.AddDbContext<NotificationsContext>(options =>
            options.UseSqlite($"Data Source={Path.Combine(directory.FullName, "notifications.db")};Pooling=False"));
        Configure(serviceCollection, builder => builder.WithEntityFrameworkOutbox<NotificationsContext>(ConfigurePolicy));
        var provider = serviceCollection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotificationsContext>().Database.EnsureCreatedAsync();
        return new(provider, async () =>
        {
            await provider.DisposeAsync();
            directory.Delete(true);
        });
    }

    private static void Configure(IServiceCollection services, Action<NotificationsBuilder> selectStore)
    {
        services.AddNotifications(null, builder =>
        {
            selectStore(builder);
            builder.AddTransport<PrintMessage, PrintTransport>("print", configure: options =>
            {
                options.SafeSummary = message => message.Label;
                options.DeduplicationScope = services => services.GetService<PrintScript>()?.Scope;
            });
            builder.AddEmail(email => email.WithFakeSmtpClient().WithSmtpSettings(settings =>
                settings.Sender("Reservations", "reserve@example.com")));
        });
    }

    private sealed record TestEnvironment(IServiceProvider Services, Func<ValueTask> Dispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => this.Dispose();
    }

    public sealed record PrintMessage(Guid Id, string Label) : INotificationMessage;

    /// <summary>Scripts the provider scope, events, and outcomes of delivery attempts in tests.</summary>
    /// <example><code>var script = new PrintScript { Scope = "print-provider" };</code></example>
    public sealed class PrintScript
    {
        public ConcurrentQueue<Guid> Attempts { get; } = new();

        public string Scope { get; set; }

        public Func<CancellationToken, Task> OnSend { get; set; }

        /// <summary>Selects a delivery outcome from the current attempt context.</summary>
        /// <example><code>script.GetOutcome = _ => new(NotificationTransportDisposition.Retryable);</code></example>
        public Func<NotificationDeliveryContext, NotificationDeliveryOutcome> GetOutcome { get; set; }
    }

    /// <summary>Delivers test messages using the registered print script.</summary>
    /// <example><code>var transport = new PrintTransport(script);</code></example>
    public sealed class PrintTransport(PrintScript script = null) : INotificationTransport<PrintMessage>
    {
        /// <inheritdoc />
        /// <example><code>await transport.SendAsync(message, context, cancellationToken);</code></example>
        public async Task<NotificationDeliveryOutcome> SendAsync(
            PrintMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken)
        {
            script?.Attempts.Enqueue(context.MessageId);
            if (script?.OnSend is { } send) await send(cancellationToken);
            return script?.GetOutcome?.Invoke(context) ??
                new(message.Label == "unknown" ? NotificationTransportDisposition.Unknown : NotificationTransportDisposition.Accepted);
        }
    }

    private sealed class SqlReader : DbCommandInterceptor
    {
        public List<string> Reads { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            this.Reads.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Exposes the outbox table for relational integration tests.</summary>
    /// <example><code>await context.Database.EnsureCreatedAsync();</code></example>
    public sealed class NotificationsContext(DbContextOptions<NotificationsContext> options) : DbContext(options), INotificationOutboxContext
    {
        /// <inheritdoc />
        public DbSet<NotificationOutboxEntity> NotificationOutbox { get; set; }
    }
}
