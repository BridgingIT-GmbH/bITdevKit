namespace BridgingIT.DevKit.Application.IntegrationTests.Queueing;

using System.Transactions;
using BridgingIT.DevKit.Application.Queueing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Exercises in-process queue subscriptions and delivery through the broker.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~InProcessQueueingBrokerTests</code></example>
[IntegrationTest("Application")]
public class InProcessQueueingBrokerTests
{
    /// <summary>The host applies a single subscription and the handler receives the committed item.</summary>
    /// <example><code>await tests.Enqueue_CommittedChange_ReachesSubscribedHandler();</code></example>
    [Fact]
    public async Task Enqueue_CommittedChange_ReachesSubscribedHandler()
    {
        // Arrange
        InProcessQueueMessageHandler.Reset();
        using var host = new HostBuilder().ConfigureServices(services =>
            services.AddQueueing().AliveEnabled(false)
                .WithSubscription<InProcessQueueMessage, InProcessQueueMessageHandler>()
                .WithInProcessBroker(new InProcessQueueBrokerConfiguration { ProcessDelay = 0 })).Build();
        await host.StartAsync();
        try
        {
            var sut = host.Services.GetRequiredService<IQueueBroker>();
            var diagnostics = host.Services.GetRequiredService<IQueueBrokerService>();
            using var transaction = new CommittableTransaction();
            var message = new InProcessQueueMessage("de");

            // Act
            await CommitAndEnqueueAsync(transaction, sut, message);

            // Assert
            (await QueueingBrokerTestSupport.WaitForAsync(async () => (await diagnostics.GetSummaryAsync()).Succeeded == 1))
                .ShouldBeTrue();
            InProcessQueueMessageHandler.LastProcessedMessageId.ShouldBe(message.MessageId);
            InProcessQueueMessageHandler.ProcessCount.ShouldBe(1);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>An aborted commit prevents the producer from enqueueing the item.</summary>
    /// <example><code>await tests.Enqueue_AbortedCommit_SkipsQueue();</code></example>
    [Fact]
    public async Task Enqueue_AbortedCommit_SkipsQueue()
    {
        var sut = Substitute.For<IQueueBroker>();
        using var transaction = new CommittableTransaction();
        using var pending = transaction.DependentClone(DependentCloneOption.RollbackIfNotComplete);

        await Should.ThrowAsync<TransactionAbortedException>(() =>
            CommitAndEnqueueAsync(transaction, sut, new InProcessQueueMessage("de")));

        await sut.DidNotReceiveWithAnyArgs().Enqueue(default);
    }

    private static async Task CommitAndEnqueueAsync(CommittableTransaction transaction, IQueueBroker broker, IQueueMessage message)
    {
        transaction.Commit();
        await broker.Enqueue(message);
    }

    [Fact]
    public async Task InProcessBroker_WhenHandlerIsRegisteredAfterWaiting_RequeuesAndProcessesMessage()
    {
        InProcessQueueMessageHandler.Reset();
        var services = QueueingBrokerTestSupport.CreateServices();
        services.AddQueueing()
            .WithInProcessBroker(new InProcessQueueBrokerConfiguration
            {
                ProcessDelay = 0,
                MessageExpiration = TimeSpan.FromMinutes(1),
                MaxDegreeOfParallelism = 1,
                EnsureOrdered = true
            });

        using var provider = services.BuildServiceProvider();
        var broker = provider.GetRequiredService<IQueueBrokerRuntime>();
        var brokerService = provider.GetRequiredService<IQueueBrokerService>();
        var message = new InProcessQueueMessage("requeue-me");

        await broker.Enqueue(message);

        var waitingAppeared = await QueueingBrokerTestSupport.WaitForAsync(async () =>
            (await brokerService.GetWaitingMessagesAsync()).Any(item => item.MessageId == message.MessageId));

        await broker.Subscribe<InProcessQueueMessage, InProcessQueueMessageHandler>();

        var processed = await QueueingBrokerTestSupport.WaitForAsync(async () =>
            InProcessQueueMessageHandler.Processed && (await brokerService.GetSummaryAsync()).Succeeded == 1);
        var summary = await brokerService.GetSummaryAsync();

        waitingAppeared.ShouldBeTrue();
        processed.ShouldBeTrue();
        InProcessQueueMessageHandler.LastProcessedMessageId.ShouldBe(message.MessageId);
        summary.WaitingForHandler.ShouldBe(0);
        summary.Succeeded.ShouldBe(1);
    }

    [Fact]
    public async Task InProcessBroker_WhenQueueIsPaused_ResumeQueueProcessesPendingMessage()
    {
        InProcessQueueMessageHandler.Reset();
        var services = QueueingBrokerTestSupport.CreateServices();
        services.AddQueueing()
            .WithInProcessBroker(new InProcessQueueBrokerConfiguration
            {
                ProcessDelay = 0,
                MessageExpiration = TimeSpan.FromMinutes(1),
                MaxDegreeOfParallelism = 1,
                EnsureOrdered = true
            });

        using var provider = services.BuildServiceProvider();
        var broker = provider.GetRequiredService<IQueueBrokerRuntime>();
        var brokerService = provider.GetRequiredService<IQueueBrokerService>();

        await broker.Subscribe<InProcessQueueMessage, InProcessQueueMessageHandler>();

        var queueName = typeof(InProcessQueueMessage).PrettyName(false);

        await brokerService.PauseQueueAsync(queueName);

        var message = new InProcessQueueMessage("pause-me");
        await broker.Enqueue(message);

        var pendingWhilePaused = await QueueingBrokerTestSupport.WaitForAsync(async () =>
        {
            var stored = (await brokerService.GetMessagesAsync(messageId: message.MessageId, isArchived: null)).SingleOrDefault();
            return stored?.Status == QueueMessageStatus.Pending;
        });

        var pausedSummary = await brokerService.GetSummaryAsync();

        await brokerService.ResumeQueueAsync(queueName);

        var processed = await QueueingBrokerTestSupport.WaitForAsync(async () =>
            InProcessQueueMessageHandler.ProcessCount == 1 && (await brokerService.GetSummaryAsync()).Succeeded == 1);
        var resumedSummary = await brokerService.GetSummaryAsync();

        pendingWhilePaused.ShouldBeTrue();
        pausedSummary.PausedQueues.ShouldContain(queueName);
        processed.ShouldBeTrue();
        resumedSummary.PausedQueues.ShouldNotContain(queueName);
        resumedSummary.Pending.ShouldBe(0);
        resumedSummary.Succeeded.ShouldBe(1);
    }

    [Fact]
    public async Task InProcessBroker_WhenArchivedMessageIsRetried_UnarchivesAndProcessesAgain()
    {
        InProcessQueueMessageHandler.Reset();
        var services = QueueingBrokerTestSupport.CreateServices();
        services.AddQueueing()
            .WithInProcessBroker(new InProcessQueueBrokerConfiguration
            {
                ProcessDelay = 0,
                MessageExpiration = TimeSpan.FromMinutes(1),
                MaxDegreeOfParallelism = 1,
                EnsureOrdered = true
            });

        using var provider = services.BuildServiceProvider();
        var broker = provider.GetRequiredService<IQueueBrokerRuntime>();
        var brokerService = provider.GetRequiredService<IQueueBrokerService>();
        var message = new InProcessQueueMessage("archive-me");

        await broker.Subscribe<InProcessQueueMessage, InProcessQueueMessageHandler>();
        await broker.Enqueue(message);

        var processedInitially = await QueueingBrokerTestSupport.WaitForAsync(async () =>
            InProcessQueueMessageHandler.ProcessCount == 1 && (await brokerService.GetSummaryAsync()).Succeeded == 1);
        processedInitially.ShouldBeTrue();

        var storedMessage = (await brokerService.GetMessagesAsync(messageId: message.MessageId, isArchived: null)).Single();

        await brokerService.ArchiveMessageAsync(storedMessage.Id);

        var archivedMessage = await brokerService.GetMessageAsync(storedMessage.Id);
        var archivedStats = await brokerService.GetMessageStatsAsync(isArchived: true);

        await brokerService.RetryMessageAsync(storedMessage.Id);

        var processedAgain = await QueueingBrokerTestSupport.WaitForAsync(async () =>
            InProcessQueueMessageHandler.ProcessCount == 2 && (await brokerService.GetSummaryAsync()).Succeeded == 1);
        var retriedMessage = await brokerService.GetMessageAsync(storedMessage.Id);

        archivedMessage.ShouldNotBeNull();
        archivedMessage.IsArchived.ShouldBeTrue();
        archivedStats.Archived.ShouldBe(1);
        processedAgain.ShouldBeTrue();
        retriedMessage.ShouldNotBeNull();
        retriedMessage.Status.ShouldBe(QueueMessageStatus.Succeeded);
        retriedMessage.IsArchived.ShouldBeFalse();
        retriedMessage.ArchivedDate.ShouldBeNull();
        retriedMessage.AttemptCount.ShouldBe(2);
    }
}
