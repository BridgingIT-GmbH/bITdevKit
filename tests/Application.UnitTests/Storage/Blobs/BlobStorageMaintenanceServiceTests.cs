// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Collections.Concurrent;
using System.Threading.Channels;
using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises blob maintenance admission and execution through its normal feature registration.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~BlobStorageMaintenanceServiceTests</code></example>
[UnitTest("Application")]
public sealed class BlobStorageMaintenanceServiceTests
{
    /// <summary>A bounded dry run and delete target only the requested store and prefix.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EnqueueBlobDeletePrefix_DryRunThenBoundedDelete_ChangesOnlyOneMatchingBlob</code></example>
    [Fact]
    public async Task EnqueueBlobDeletePrefix_DryRunThenBoundedDelete_ChangesOnlyOneMatchingBlob()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddBlobStorage()
            .WithMaintenanceService(o => o.AutomaticSweeps(false))
            .WithInMemoryClient("reports")
            .WithInMemoryClient("archive");
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>();
        var reports = factory.CreateClient("reports");
        var archive = factory.CreateClient("archive");
        var first = new BlobKey("exports", "temp/first.txt");
        var second = new BlobKey("exports", "temp/second.txt");
        var keep = new BlobKey("exports", "keep.txt");
        (await reports.UploadTextAsync(first, "one")).IsSuccess.ShouldBeTrue();
        (await reports.UploadTextAsync(second, "two")).IsSuccess.ShouldBeTrue();
        (await reports.UploadTextAsync(keep, "keep")).IsSuccess.ShouldBeTrue();
        (await archive.UploadTextAsync(first, "archive")).IsSuccess.ShouldBeTrue();
        var sut = host.Services.GetRequiredService<IBlobStorageMaintenanceQueue>();
        var worker = host.Services.GetRequiredService<BlobStorageMaintenanceService>();
        var request = new BlobDeletePrefixMaintenanceRequest("REPORTS", "exports", "temp/", new() { MaxItems = 2, DryRun = true });

        await host.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => worker.GetStatus().IsRunning);
            var dryRun = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueBlobDeletePrefix(request));
            var deletion = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueBlobDeletePrefix(
                request with { Options = new() { MaxItems = 1 } }));
            var sweep = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueRetentionSweep());

            dryRun.IsSuccess.ShouldBeTrue();
            dryRun.Value.CandidateCount.ShouldBe(2);
            dryRun.Value.DeletedCount.ShouldBe(0);
            deletion.IsSuccess.ShouldBeTrue();
            deletion.Value.CandidateCount.ShouldBe(1);
            deletion.Value.DeletedCount.ShouldBe(1);
            (await reports.ExistsAsync(first)).Value.ShouldBeFalse();
            (await reports.ExistsAsync(second)).Value.ShouldBeTrue();
            (await reports.ExistsAsync(keep)).Value.ShouldBeTrue();
            (await archive.ExistsAsync(first)).Value.ShouldBeTrue();
            sweep.IsSuccess.ShouldBeTrue();
            sweep.Value.SupportedClientCount.ShouldBe(2);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>Admission rejects malformed requests and execution identifies an unregistered store.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EnqueueBlobDeletePrefix_InvalidTargets_ReturnsValidationOrNotFound</code></example>
    [Fact]
    public async Task EnqueueBlobDeletePrefix_InvalidTargets_ReturnsValidationOrNotFound()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddBlobStorage().WithMaintenanceService(o => o.AutomaticSweeps(false)).WithInMemoryClient("reports");
        using var host = builder.Build();
        var sut = host.Services.GetRequiredService<IBlobStorageMaintenanceQueue>();
        var worker = host.Services.GetRequiredService<BlobStorageMaintenanceService>();
        var request = new BlobDeletePrefixMaintenanceRequest("missing", "exports", "temp/", new() { MaxItems = 1 });

        sut.EnqueueBlobDeletePrefix(request).HasError<ServiceUnavailableError>().ShouldBeTrue();
        sut.EnqueueBlobDeletePrefix(null).HasError<BlobStoreValidationError>().ShouldBeTrue();
        sut.EnqueueBlobDeletePrefix(request with { StoreName = " " }).HasError<BlobStoreValidationError>().ShouldBeTrue();
        sut.EnqueueBlobDeletePrefix(request with { Container = "" }).HasError<BlobStoreValidationError>().ShouldBeTrue();
        sut.EnqueueBlobDeletePrefix(request with { Options = null }).HasError<BlobStoreValidationError>().ShouldBeTrue();
        sut.EnqueueBlobDeletePrefix(request with { Options = new() }).HasError<BlobStoreValidationError>().ShouldBeTrue();
        sut.EnqueueBlobDeletePrefix(request with { Options = new() { MaxItems = 1, Take = 0 } }).HasError<BlobStoreValidationError>().ShouldBeTrue();
        sut.EnqueueBlobDeletePrefix(request with { Prefix = " " }).HasError<BlobStoreQueryTooBroadError>().ShouldBeTrue();

        await host.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => worker.GetStatus().IsRunning);
            var result = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueBlobDeletePrefix(request));
            result.HasError<NotFoundError>().ShouldBeTrue();
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>A helper failure retains deletion details and an unexpected fault leaves the next request runnable.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EnqueueBlobDeletePrefix_PartialFailureAndException_CompleteWithoutStoppingWorker</code></example>
    [Fact]
    public async Task EnqueueBlobDeletePrefix_PartialFailureAndException_CompleteWithoutStoppingWorker()
    {
        var first = new BlobKey("exports", "temp/first.txt");
        var second = new BlobKey("exports", "temp/second.txt");
        var client = Substitute.For<IBlobStoreClient>();
        client.ListPageAsync(Arg.Is<BlobQuery>(query => query.Prefix == "temp/"), Arg.Any<CancellationToken>())
            .Returns(Result<BlobPage>.Success(new()
            {
                Items = [new() { Key = first, ETag = "first" }, new() { Key = second, ETag = "second" }]
            }));
        client.ListPageAsync(Arg.Is<BlobQuery>(query => query.Prefix == "fault/"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Result<BlobPage>>(new InvalidOperationException("Provider fault")));
        client.DeleteAsync(first, Arg.Is<BlobDeleteOptions>(options => options.IfMatchETag == "first"), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        client.DeleteAsync(second, Arg.Is<BlobDeleteOptions>(options => options.IfMatchETag == "second"), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(new ConflictError("The blob changed after discovery.")));
        var factory = Substitute.For<IBlobStoreClientFactory>();
        factory.GetRegistrations().Returns(new[] { new BlobStoreClientRegistration { Name = "reports" } });
        factory.CreateClient("reports").Returns(client);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddScoped<IBlobStoreClientFactory>(_ => factory);
        builder.Services.AddBlobStorage().WithMaintenanceService(o => o.AutomaticSweeps(false));
        using var host = builder.Build();
        var worker = host.Services.GetRequiredService<BlobStorageMaintenanceService>();
        var sut = host.Services.GetRequiredService<IBlobStorageMaintenanceQueue>();
        var request = new BlobDeletePrefixMaintenanceRequest("reports", "exports", "temp/", new() { MaxItems = 2, ContinueOnError = true });

        await host.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => worker.GetStatus().IsRunning);
            var partial = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueBlobDeletePrefix(request));
            var failed = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueBlobDeletePrefix(request with { Prefix = "fault/" }));
            var next = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueRetentionSweep());

            partial.HasError<BlobStoreTransferError>().ShouldBeTrue();
            partial.Value.CandidateCount.ShouldBe(2);
            partial.Value.DeletedCount.ShouldBe(1);
            partial.Value.Failures.Count.ShouldBe(1);
            failed.IsFailure.ShouldBeTrue();
            next.IsSuccess.ShouldBeTrue();
            await client.Received(1).DeleteAsync(first, Arg.Is<BlobDeleteOptions>(options => options.IfMatchETag == "first"), Arg.Any<CancellationToken>());
            await client.Received(1).DeleteAsync(second, Arg.Is<BlobDeleteOptions>(options => options.IfMatchETag == "second"), Arg.Any<CancellationToken>());
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>Repeated registration shares one worker. Shutdown cancels unclaimed work and a fresh host starts with an empty queue.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EnqueueBlobDeletePrefix_ShutdownThenRestart_SettlesAndDiscardsOldWork</code></example>
    [Fact]
    public async Task EnqueueBlobDeletePrefix_ShutdownThenRestart_SettlesAndDiscardsOldWork()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = Substitute.For<IBlobStoreClient>();
        client.ListPageAsync(Arg.Is<BlobQuery>(query => query.Prefix == "first/"), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                entered.TrySetResult();
                var token = call.Arg<CancellationToken>();
                using var registration = token.Register(() => cancelled.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result<BlobPage>.Success(new());
            });
        client.ListPageAsync(Arg.Is<BlobQuery>(query => query.Prefix == "fresh/"), Arg.Any<CancellationToken>())
            .Returns(Result<BlobPage>.Success(new()));
        var factory = Substitute.For<IBlobStoreClientFactory>();
        factory.GetRegistrations().Returns(new[] { new BlobStoreClientRegistration { Name = "reports" } });
        factory.CreateClient("reports").Returns(client);
        var request = new BlobDeletePrefixMaintenanceRequest("reports", "exports", "first/", new() { MaxItems = 1 });
        Guid pendingId;
        using (var host = BuildHost())
        {
            var worker = host.Services.GetRequiredService<BlobStorageMaintenanceService>();
            var queue = host.Services.GetRequiredService<IBlobStorageMaintenanceQueue>();
            queue.ShouldBeSameAs(worker);
            host.Services.GetServices<IHostedService>().OfType<BlobStorageMaintenanceService>().Single().ShouldBeSameAs(worker);

            await host.StartAsync();
            try
            {
                await StorageMaintenanceTestHost.WaitUntilAsync(() => worker.GetStatus().IsRunning);
                var active = StorageMaintenanceTestHost.CompleteAsync(queue.EnqueueBlobDeletePrefix(request));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var waiting = queue.EnqueueBlobDeletePrefix(request with { Prefix = "pending/" });
                var pending = StorageMaintenanceTestHost.CompleteAsync(waiting);
                pendingId = waiting.Value.RequestId;
                queue.EnqueueBlobDeletePrefix(request with { Prefix = "rejected/" }).HasError<ServiceUnavailableError>().ShouldBeTrue();

                await host.StopAsync();
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                (await active).HasError<OperationCancelledError>().ShouldBeTrue();
                (await pending).HasError<OperationCancelledError>().ShouldBeTrue();
                queue.EnqueueBlobDeletePrefix(request).HasError<ServiceUnavailableError>().ShouldBeTrue();
            }
            finally
            {
                await host.StopAsync();
            }
        }

        using var restarted = BuildHost();
        var sut = restarted.Services.GetRequiredService<BlobStorageMaintenanceService>();
        await restarted.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => sut.GetStatus().IsRunning);
            var current = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueBlobDeletePrefix(request with { Prefix = "fresh/" }));

            current.IsSuccess.ShouldBeTrue();
            sut.GetWorkStatus(pendingId).ShouldBeNull();
            await client.Received(1).ListPageAsync(Arg.Is<BlobQuery>(query => query.Prefix == "first/"), Arg.Any<CancellationToken>());
            await client.Received(1).ListPageAsync(Arg.Is<BlobQuery>(query => query.Prefix == "fresh/"), Arg.Any<CancellationToken>());
            await client.DidNotReceive().ListPageAsync(Arg.Is<BlobQuery>(query => query.Prefix == "pending/" || query.Prefix == "rejected/"), Arg.Any<CancellationToken>());
        }
        finally
        {
            await restarted.StopAsync();
        }

        IHost BuildHost()
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddScoped<IBlobStoreClientFactory>(_ => factory);
            builder.Services.AddBlobStorage();
            builder.Services.AddBlobStorage().WithMaintenanceService(o => o.AutomaticSweeps(false).QueueCapacity(1));
            return builder.Build();
        }
    }

    /// <summary>Automatic sweeps use configured limits and delay the next attempt after a failed sweep.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AutomaticSweep_FirstAttemptFails_WaitsFullConfiguredIntervalBeforeRetry</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticSweep_FirstAttemptFails_WaitsFullConfiguredIntervalBeforeRetry(bool custom)
    {
        var clock = new SweepClock();
        var requests = new ConcurrentQueue<BlobRetentionSweepRequest>();
        var provider = Substitute.For<IBlobStoreProvider, IBlobStoreRetentionProvider>();
        var retention = (IBlobStoreRetentionProvider)provider;
        var attempts = 0;
        retention.SweepExpiredAsync(Arg.Any<BlobRetentionSweepRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Enqueue(call.Arg<BlobRetentionSweepRequest>());
                return Interlocked.Increment(ref attempts) == 1
                    ? Result<BlobRetentionSweepResult>.Failure(new BlobStoreProviderError("The provider is unavailable."))
                    : Result<BlobRetentionSweepResult>.Success(new());
            });
        var initialDelay = TimeSpan.FromSeconds(custom ? 7 : 15);
        var interval = custom ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(1);
        var builder = Host.CreateApplicationBuilder();
        // Only the maintenance worker under test uses this scheduling clock.
        builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<BlobStorageMaintenanceService>(sp, clock));
        builder.Services.AddMetricsStorage(configure: options => options.Enabled(false));
        var feature = builder.Services.AddBlobStorage();
        if (custom)
        {
            feature.WithMaintenanceService(o => o.StartupDelay(initialDelay).SweepInterval(interval)
                .BatchSize(12).MaxBatchesPerStore(2).BatchDelay(TimeSpan.FromMilliseconds(20)));
        }

        feature.RegisterClient("reports", _ => provider, lifetime: ServiceLifetime.Singleton);
        using var host = builder.Build();
        var sut = host.Services.GetRequiredService<BlobStorageMaintenanceService>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await host.StartAsync(timeout.Token);
        try
        {
            (await clock.Delays.Reader.ReadAsync(timeout.Token)).ShouldBe(initialDelay);
            sut.GetStatus().QueueCapacity.ShouldBe(32);
            clock.Advance(initialDelay - TimeSpan.FromTicks(1));
            requests.ShouldBeEmpty();
            clock.Advance(TimeSpan.FromTicks(1));

            (await clock.Delays.Reader.ReadAsync(timeout.Token)).ShouldBe(interval);
            var request = requests.Single();
            request.BatchSize.ShouldBe(custom ? 12 : 1000);
            request.MaxBatches.ShouldBe(custom ? 2 : 10);
            request.BatchDelay.ShouldBe(custom ? TimeSpan.FromMilliseconds(20) : TimeSpan.Zero);
            request.ExpiresOnOrBefore.ShouldBe(clock.GetUtcNow());
            sut.GetStatus().LastWorkOutcome.ShouldBe(BackgroundWorkOutcome.Failed);
            sut.GetStatus().IsRunning.ShouldBeTrue();
            clock.Advance(interval - TimeSpan.FromTicks(1));
            requests.Count.ShouldBe(1);
            clock.Advance(TimeSpan.FromTicks(1));

            (await clock.Delays.Reader.ReadAsync(timeout.Token)).ShouldBe(interval);
            requests.Count.ShouldBe(2);
            requests.Last().ExpiresOnOrBefore.ShouldBe(request.ExpiresOnOrBefore + interval);
            sut.GetStatus().LastWorkOutcome.ShouldBe(BackgroundWorkOutcome.Succeeded);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>Fluent configuration rejects nonpositive capacities and timings and negative delays.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithMaintenanceService_InvalidLimits_ThrowsDuringFeatureSetup</code></example>
    [Fact]
    public void WithMaintenanceService_InvalidLimits_ThrowsDuringFeatureSetup()
    {
        var services = new ServiceCollection();
        var sut = services.AddBlobStorage();

        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o => o.QueueCapacity(0)));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o => o.WorkHistoryCapacity(-1)));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o => o.StartupDelay(TimeSpan.FromTicks(-1))));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o => o.SweepInterval(TimeSpan.Zero)));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o => o.StopTimeout(TimeSpan.Zero)));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o => o.BatchSize(0)));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o => o.MaxBatchesPerStore(0)));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o => o.BatchDelay(TimeSpan.FromTicks(-1))));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.WithMaintenanceService(o =>
            o.AutomaticSweepWorkOptions(new() { MaxQueueAge = TimeSpan.Zero })))
            .ParamName.ShouldBe(nameof(BackgroundWorkOptions.MaxQueueAge));
        Should.Throw<ArgumentOutOfRangeException>(() => services.AddDocumentStorage().WithMaintenanceService(o =>
            o.Enabled(false).AutomaticSweepWorkOptions(new() { ExecutionTimeout = TimeSpan.FromTicks(-1) })))
            .ParamName.ShouldBe(nameof(BackgroundWorkOptions.ExecutionTimeout));
    }

    internal sealed class SweepClock : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();

        public Channel<TimeSpan> Delays { get; } = Channel.CreateUnbounded<TimeSpan>();

        public void Advance(TimeSpan elapsed) => this.clock.Advance(elapsed);

        public override DateTimeOffset GetUtcNow() => this.clock.GetUtcNow();

        public override long GetTimestamp() => this.clock.GetTimestamp();

        public override long TimestampFrequency => this.clock.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = this.clock.CreateTimer(callback, state, dueTime, period);
            this.Delays.Writer.TryWrite(dueTime);
            return timer;
        }
    }
}
