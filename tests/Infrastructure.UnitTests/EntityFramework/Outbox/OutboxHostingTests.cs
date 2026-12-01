// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Outbox;

using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Domain.Outbox;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Verifies startup ordering and purge precedence for the polling outbox workers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~OutboxHostingTests</code></example>
public class OutboxHostingTests
{
    /// <summary>Correlates startup purges while preserving precedence and the domain outbox's readiness gate.</summary>
    /// <example><code>dotnet test --filter Startup_WaitsForReadinessAndPreservesPurgePrecedence</code></example>
    [Fact]
    public async Task Startup_WaitsForReadinessAndPreservesPurgePrecedence()
    {
        using var started = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var timeout = TimeSpan.FromSeconds(5);
        var interval = TimeSpan.FromMinutes(1);
        var domain = Substitute.For<IOutboxDomainEventWorker>();
        var message = Substitute.For<IOutboxMessageWorker>();
        var email = Substitute.For<IOutboxNotificationEmailWorker>();
        var database = Substitute.For<IDatabaseReadyService>();
        var waitingForDatabase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var databaseReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var domainPurged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messagePurged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var emailPurged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        database.WaitForReadyAsync(null, null, null, Arg.Any<CancellationToken>()).Returns(call =>
        {
            waitingForDatabase.TrySetResult();
            return databaseReady.Task.WaitAsync(call.ArgAt<CancellationToken>(3));
        });
        domain.PurgeAsync(true, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            domainPurged.TrySetResult(CorrelationId.Current);
            return Task.CompletedTask;
        });
        message.PurgeAsync(true, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            messagePurged.TrySetResult(CorrelationId.Current);
            return Task.CompletedTask;
        });
        email.PurgeAsync(false, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            emailPurged.TrySetResult(CorrelationId.Current);
            return Task.CompletedTask;
        });

        using var domainService = new OutboxDomainEventService(NullLoggerFactory.Instance, domain, lifetime, database,
            new() { Enabled = true, StartupDelay = TimeSpan.Zero, ProcessingInterval = interval, PurgeOnStartup = true, PurgeProcessedOnStartup = true });
        using var messageService = new OutboxMessageService(NullLoggerFactory.Instance, message, lifetime,
            new() { Enabled = true, StartupDelay = TimeSpan.Zero, ProcessingInterval = interval, PurgeOnStartup = true, PurgeProcessedOnStartup = true });
        using var emailService = new OutboxNotificationEmailService(NullLoggerFactory.Instance, email, lifetime,
            new() { Enabled = true, StartupDelay = TimeSpan.Zero, ProcessingInterval = interval, PurgeOnStartup = true, PurgeProcessedOnStartup = true });
        BackgroundWorkerService[] workers = [domainService, messageService, emailService];
        await Task.WhenAll(workers.Select(worker => worker.StartAsync(default)));

        started.Cancel();
        await Task.WhenAll(waitingForDatabase.Task, messagePurged.Task, emailPurged.Task).WaitAsync(timeout);
        domainPurged.Task.IsCompleted.ShouldBeFalse();
        databaseReady.SetResult();
        await domainPurged.Task.WaitAsync(timeout);

        await Task.WhenAll(workers.Select(worker => worker.StopAsync(default))).WaitAsync(timeout);

        var correlations = await Task.WhenAll(domainPurged.Task, messagePurged.Task, emailPurged.Task).WaitAsync(timeout);
        correlations.ShouldAllBe(id => CorrelationId.IsValid(id));
        var history = workers.Select(worker => worker.GetWorkSnapshot().Recent.ShouldHaveSingleItem()).ToArray();
        history.ShouldAllBe(work => work.Trigger == BackgroundWorkTrigger.Startup && work.Outcome == BackgroundWorkOutcome.Succeeded);
        history.Select(work => work.CorrelationId).ShouldBe(correlations);
        await domain.Received(1).PurgeAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await message.Received(1).PurgeAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await email.Received(1).PurgeAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await domain.DidNotReceive().ProcessAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await message.DidNotReceive().ProcessAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await email.DidNotReceive().ProcessAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
