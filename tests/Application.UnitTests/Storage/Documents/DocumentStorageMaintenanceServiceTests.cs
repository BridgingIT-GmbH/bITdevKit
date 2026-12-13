// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Collections.Concurrent;
using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Exercises the hosted document maintenance worker through the feature's submission API.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DocumentStorageMaintenanceServiceTests</code></example>
[UnitTest("Application")]
public sealed class DocumentStorageMaintenanceServiceTests
{
    /// <summary>A bounded query and dry run only select matching records from the named client.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EnqueueDeleteByQuery_DryRunThenBoundedDelete_ChangesOnlyOneMatchingDocument</code></example>
    [Fact]
    public async Task EnqueueDeleteByQuery_DryRunThenBoundedDelete_ChangesOnlyOneMatchingDocument()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddDocumentStorage()
            .WithMaintenanceService(o => o.AutomaticSweeps(false))
            .WithProvider<Report>(_ => new InMemoryDocumentStoreProvider(), lifetime: ServiceLifetime.Singleton, name: "primary")
            .WithProvider<Report>(_ => new InMemoryDocumentStoreProvider(), lifetime: ServiceLifetime.Singleton, name: "archive", isDefault: false);
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDocumentStoreClientFactory>();
        var primary = factory.CreateClient<Report>("primary");
        var archive = factory.CreateClient<Report>("archive");
        var first = new DocumentKey("reports", "temp-a");
        var second = new DocumentKey("reports", "temp-b");
        var keep = new DocumentKey("reports", "keep");
        (await primary.UpsertAsync(first, new())).IsSuccess.ShouldBeTrue();
        (await primary.UpsertAsync(second, new())).IsSuccess.ShouldBeTrue();
        (await primary.UpsertAsync(keep, new())).IsSuccess.ShouldBeTrue();
        (await archive.UpsertAsync(first, new())).IsSuccess.ShouldBeTrue();
        var worker = host.Services.GetRequiredService<DocumentStorageMaintenanceService>();
        var sut = host.Services.GetRequiredService<IDocumentStorageMaintenanceQueue>();
        sut.ShouldBeSameAs(worker);
        host.Services.GetServices<IHostedService>().OfType<DocumentStorageMaintenanceService>().Single().ShouldBeSameAs(worker);
        var query = DocumentQueries.Query().ForKey("reports", "temp-").WithRowKeyPrefix().Build();
        var request = new DocumentDeleteByQueryMaintenanceRequest<Report>("primary", query, new() { MaxItems = 2, DryRun = true });

        await host.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => worker.GetStatus().IsRunning);
            var dryRun = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueDeleteByQuery(request));
            var deletion = sut.EnqueueDeleteByQuery(request with { Options = new() { MaxItems = 1 } });
            var sweeping = sut.EnqueueRetentionSweep();
            var deleted = await StorageMaintenanceTestHost.CompleteAsync(deletion);
            var sweep = await StorageMaintenanceTestHost.CompleteAsync(sweeping);

            dryRun.IsSuccess.ShouldBeTrue();
            dryRun.Value.Items.ShouldBe([first, second]);
            deleted.IsSuccess.ShouldBeTrue();
            deleted.Value.Items.ShouldBe([first]);
            (await primary.ExistsAsync(first)).Value.ShouldBeFalse();
            (await primary.ExistsAsync(second)).Value.ShouldBeTrue();
            (await primary.ExistsAsync(keep)).Value.ShouldBeTrue();
            (await archive.ExistsAsync(first)).Value.ShouldBeTrue();
            sweep.IsSuccess.ShouldBeTrue();
            sweep.Value.Count.ShouldBe(2);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>The named client retains its broad-query policy at execution time.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EnqueueDeleteByQuery_UnapprovedScansDoNotMutateStoredDocuments</code></example>
    [Fact]
    public async Task EnqueueDeleteByQuery_UnapprovedScansDoNotMutateStoredDocuments()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddDocumentStorage()
            .WithMaintenanceService(o => o.AutomaticSweeps(false))
            .WithProvider<Report>(_ => new InMemoryDocumentStoreProvider(), lifetime: ServiceLifetime.Singleton, name: "primary");
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IDocumentStoreClientFactory>().CreateClient<Report>("primary");
        var key = new DocumentKey("reports", "keep");
        (await client.UpsertAsync(key, new())).IsSuccess.ShouldBeTrue();
        var worker = host.Services.GetRequiredService<DocumentStorageMaintenanceService>();
        var sut = host.Services.GetRequiredService<IDocumentStorageMaintenanceQueue>();
        var request = new DocumentDeleteByQueryMaintenanceRequest<Report>("primary", new(), new() { MaxItems = 1 });

        sut.EnqueueDeleteByQuery<Report>(null).HasError<DocumentStoreInvalidQueryError>().ShouldBeTrue();
        sut.EnqueueDeleteByQuery(request with { ClientName = " " }).HasError<DocumentStoreInvalidQueryError>().ShouldBeTrue();
        sut.EnqueueDeleteByQuery(request with { Query = null }).HasError<DocumentStoreInvalidQueryError>().ShouldBeTrue();
        sut.EnqueueDeleteByQuery(request with { Query = new() { Take = 0 } }).HasError<DocumentStoreInvalidQueryError>().ShouldBeTrue();
        sut.EnqueueDeleteByQuery(request with { Options = new() { MaxItems = 0 } }).HasError<DocumentStoreInvalidQueryError>().ShouldBeTrue();

        await host.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => worker.GetStatus().IsRunning);
            var missing = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueDeleteByQuery(request with { ClientName = "missing" }));
            var unapproved = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueDeleteByQuery(request));
            var providerDisallows = await StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueDeleteByQuery(
                request with { Query = new() { AllowFullScan = true } }));

            missing.HasError<NotFoundError>().ShouldBeTrue();
            unapproved.IsFailure.ShouldBeTrue();
            providerDisallows.IsFailure.ShouldBeTrue();
            (await client.ExistsAsync(key)).Value.ShouldBeTrue();
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>Observed ETags and partial key results survive the worker boundary.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EnqueueDeleteByQuery_EtagConflict_ReportsPartialAndHonorsFailurePolicy</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnqueueDeleteByQuery_EtagConflict_ReportsPartialAndHonorsFailurePolicy(bool continueOnError)
    {
        var first = new DocumentKey("reports", "a");
        var second = new DocumentKey("reports", "b");
        var third = new DocumentKey("reports", "c");
        var client = Substitute.For<IDocumentStoreClient<Report>>();
        client.FindPageAsync(Arg.Any<DocumentQuery>(), Arg.Any<CancellationToken>()).Returns(Result<DocumentPage<Report>>.Success(new()
        {
            Items = [
                new() { Key = first, ETag = "first", Value = new() },
                new() { Key = second, ETag = "second", Value = new() },
                new() { Key = third, ETag = "third", Value = new() }]
        }));
        client.DeleteAsync(first, Arg.Is<DocumentDeleteOptions>(options => options.IfMatchETag == "first"), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        client.DeleteAsync(second, Arg.Is<DocumentDeleteOptions>(options => options.IfMatchETag == "second"), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(new ConflictError("The record changed after discovery.")));
        client.DeleteAsync(third, Arg.Is<DocumentDeleteOptions>(options => options.IfMatchETag == "third"), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        var factory = Substitute.For<IDocumentStoreClientFactory>();
        factory.CreateClient<Report>("primary").Returns(client);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddScoped<IDocumentStoreClientFactory>(_ => factory);
        builder.Services.AddDocumentStorage().WithMaintenanceService(o => o.AutomaticSweeps(false));
        using var host = builder.Build();
        var worker = host.Services.GetRequiredService<DocumentStorageMaintenanceService>();
        var sut = host.Services.GetRequiredService<IDocumentStorageMaintenanceQueue>();
        var query = DocumentQueries.Query().ForKey("reports", "a").Build();

        await host.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => worker.GetStatus().IsRunning);
            var admitted = sut.EnqueueDeleteByQuery(new DocumentDeleteByQueryMaintenanceRequest<Report>(
                "primary", query, new() { MaxItems = 3, ContinueOnError = continueOnError }));
            var result = await StorageMaintenanceTestHost.CompleteAsync(admitted);

            result.IsSuccess.ShouldBeTrue();
            result.Value.FailedKeys.ShouldBe([second]);
            result.Value.Items.ShouldBe(continueOnError ? [first, third] : [first]);
            worker.GetWorkStatus(admitted.Value.RequestId).Outcome.ShouldBe(BackgroundWorkOutcome.Partial);
            await client.Received(1).DeleteAsync(second, Arg.Is<DocumentDeleteOptions>(options => options.IfMatchETag == "second"), Arg.Any<CancellationToken>());
            await client.Received(continueOnError ? 1 : 0)
                .DeleteAsync(third, Arg.Is<DocumentDeleteOptions>(options => options.IfMatchETag == "third"), Arg.Any<CancellationToken>());
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>Each worker can be disabled or left in queue-only mode independently of storage access.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithMaintenanceService_DisabledFeature_LeavesClientsAndOtherQueueAvailable</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithMaintenanceService_DisabledFeature_LeavesClientsAndOtherQueueAvailable(bool disableDocument)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddBlobStorage()
            .WithMaintenanceService(o => o.Enabled(disableDocument).AutomaticSweeps(false))
            .WithInMemoryClient("reports");
        builder.Services.AddDocumentStorage()
            .WithMaintenanceService(o => o.Enabled(!disableDocument).AutomaticSweeps(false))
            .WithProvider<Report>(_ => new InMemoryDocumentStoreProvider(), lifetime: ServiceLifetime.Singleton);
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var blobWorker = host.Services.GetRequiredService<BlobStorageMaintenanceService>();
        var documentWorker = host.Services.GetRequiredService<DocumentStorageMaintenanceService>();
        var active = disableDocument ? (BackgroundWorkerService)blobWorker : documentWorker;
        var disabled = disableDocument ? (BackgroundWorkerService)documentWorker : blobWorker;

        await host.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => active.GetStatus().IsRunning &&
                disabled.GetStatus().Lifecycle == BackgroundWorkerLifecycle.Disabled);
            if (disableDocument)
            {
                var sut = host.Services.GetRequiredService<IDocumentStorageMaintenanceQueue>();
                sut.EnqueueRetentionSweep().HasError<ServiceUnavailableError>().ShouldBeTrue();
                (await StorageMaintenanceTestHost.CompleteAsync(blobWorker.EnqueueRetentionSweep())).IsSuccess.ShouldBeTrue();
            }
            else
            {
                var sut = host.Services.GetRequiredService<IBlobStorageMaintenanceQueue>();
                sut.EnqueueRetentionSweep().HasError<ServiceUnavailableError>().ShouldBeTrue();
                (await StorageMaintenanceTestHost.CompleteAsync(documentWorker.EnqueueRetentionSweep())).IsSuccess.ShouldBeTrue();
            }

            var blob = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
            var document = scope.ServiceProvider.GetRequiredService<IDocumentStoreClient<Report>>();
            var blobKey = new BlobKey("exports", "one.txt");
            var documentKey = new DocumentKey("reports", "one");
            (await blob.UploadTextAsync(blobKey, "one")).IsSuccess.ShouldBeTrue();
            (await document.UpsertAsync(documentKey, new())).IsSuccess.ShouldBeTrue();
            (await blob.ExistsAsync(blobKey)).Value.ShouldBeTrue();
            (await document.ExistsAsync(documentKey)).Value.ShouldBeTrue();
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>Default feature registration starts one automatic sweep after startup and another one hour after completion.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AutomaticSweep_DefaultSchedule_RunsAfterStartupAndEachInterval</code></example>
    [Fact]
    public async Task AutomaticSweep_DefaultSchedule_RunsAfterStartupAndEachInterval()
    {
        var clock = new BlobStorageMaintenanceServiceTests.SweepClock();
        var requests = new ConcurrentQueue<DocumentRetentionSweepRequest>();
        var provider = Substitute.For<IDocumentStoreProvider, IDocumentStoreRetentionProvider>();
        var retention = (IDocumentStoreRetentionProvider)provider;
        retention.SweepExpiredAsync(Arg.Any<DocumentRetentionSweepRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<DocumentRetentionSweepRequest>();
                requests.Enqueue(request);
                return Result<DocumentRetentionSweepResult>.Success(new() { DocumentType = request.DocumentType });
            });
        var builder = Host.CreateApplicationBuilder();
        // Only the maintenance worker under test uses this scheduling clock.
        builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<DocumentStorageMaintenanceService>(sp, clock));
        builder.Services.AddMetricsStorage(configure: options => options.Enabled(false));
        builder.Services.AddDocumentStorage().WithProvider<Report>(_ => provider, lifetime: ServiceLifetime.Singleton);
        using var host = builder.Build();
        var sut = host.Services.GetRequiredService<DocumentStorageMaintenanceService>();
        var initialDelay = TimeSpan.FromSeconds(15);
        var interval = TimeSpan.FromHours(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await host.StartAsync(timeout.Token);
        try
        {
            host.Services.GetServices<IHostedService>().OfType<DocumentStorageMaintenanceService>().Single().ShouldBeSameAs(sut);
            host.Services.GetRequiredService<IDocumentStorageMaintenanceQueue>().ShouldBeSameAs(sut);
            (await clock.Delays.Reader.ReadAsync(timeout.Token)).ShouldBe(initialDelay);
            sut.GetStatus().QueueCapacity.ShouldBe(32);
            clock.Advance(initialDelay - TimeSpan.FromTicks(1));
            requests.ShouldBeEmpty();
            clock.Advance(TimeSpan.FromTicks(1));

            (await clock.Delays.Reader.ReadAsync(timeout.Token)).ShouldBe(interval);
            var first = requests.Single();
            first.VisibilityCutoff.ShouldBe(clock.GetUtcNow());
            first.BatchSize.ShouldBe(1000);
            first.MaxBatches.ShouldBe(10);
            first.BatchDelay.ShouldBe(TimeSpan.Zero);
            clock.Advance(interval - TimeSpan.FromTicks(1));
            requests.Count.ShouldBe(1);
            clock.Advance(TimeSpan.FromTicks(1));

            (await clock.Delays.Reader.ReadAsync(timeout.Token)).ShouldBe(interval);
            requests.Count.ShouldBe(2);
            requests.Last().VisibilityCutoff.ShouldBe(first.VisibilityCutoff + interval);
            sut.GetStatus().LastWorkOutcome.ShouldBe(BackgroundWorkOutcome.Succeeded);
            sut.GetWorkSnapshot().Recent.Select(work => work.Trigger).ShouldBe([BackgroundWorkTrigger.Periodic, BackgroundWorkTrigger.Periodic]);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>A full queue for either storage feature leaves the other worker able to finish work.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MaintenanceQueue_OtherWorkerHasFullQueue_CompletesIndependently</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaintenanceQueue_OtherWorkerHasFullQueue_CompletesIndependently(bool blockDocument)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blobs = Substitute.For<IBlobStoreClient>();
        blobs.ListPageAsync(Arg.Any<BlobQuery>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (!blockDocument)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(call.Arg<CancellationToken>());
            }

            return Result<BlobPage>.Success(new());
        });
        var blobFactory = Substitute.For<IBlobStoreClientFactory>();
        blobFactory.GetRegistrations().Returns(new[] { new BlobStoreClientRegistration { Name = "reports" } });
        blobFactory.CreateClient("reports").Returns(blobs);
        var documents = Substitute.For<IDocumentStoreClient<Report>>();
        documents.FindPageAsync(Arg.Any<DocumentQuery>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (blockDocument)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(call.Arg<CancellationToken>());
            }

            return Result<DocumentPage<Report>>.Success(new());
        });
        var documentFactory = Substitute.For<IDocumentStoreClientFactory>();
        documentFactory.CreateClient<Report>("primary").Returns(documents);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddScoped<IBlobStoreClientFactory>(_ => blobFactory);
        builder.Services.AddScoped<IDocumentStoreClientFactory>(_ => documentFactory);
        builder.Services.AddBlobStorage().WithMaintenanceService(o => o.AutomaticSweeps(false).QueueCapacity(1));
        builder.Services.AddDocumentStorage().WithMaintenanceService(o => o.AutomaticSweeps(false).QueueCapacity(1));

        using var host = builder.Build();
        var blobWorker = host.Services.GetRequiredService<BlobStorageMaintenanceService>();
        var documentWorker = host.Services.GetRequiredService<DocumentStorageMaintenanceService>();
        var blobRequest = new BlobDeletePrefixMaintenanceRequest("reports", "exports", "temp/", new() { MaxItems = 1 });
        var documentRequest = new DocumentDeleteByQueryMaintenanceRequest<Report>(
            "primary", DocumentQueries.Query().ForKey("reports", "temp").Build(), new() { MaxItems = 1 });

        await host.StartAsync();
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => blobWorker.GetStatus().IsRunning && documentWorker.GetStatus().IsRunning);
            if (blockDocument)
            {
                var sut = host.Services.GetRequiredService<IDocumentStorageMaintenanceQueue>();
                var active = StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueDeleteByQuery(documentRequest));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var waiting = StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueDeleteByQuery(documentRequest));
                sut.EnqueueDeleteByQuery(documentRequest).HasError<ServiceUnavailableError>().ShouldBeTrue();
                (await StorageMaintenanceTestHost.CompleteAsync(blobWorker.EnqueueBlobDeletePrefix(blobRequest))).IsSuccess.ShouldBeTrue();
                active.IsCompleted.ShouldBeFalse();
                release.TrySetResult();
                (await active).IsSuccess.ShouldBeTrue();
                (await waiting).IsSuccess.ShouldBeTrue();
            }
            else
            {
                var sut = host.Services.GetRequiredService<IBlobStorageMaintenanceQueue>();
                var active = StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueBlobDeletePrefix(blobRequest));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var waiting = StorageMaintenanceTestHost.CompleteAsync(sut.EnqueueBlobDeletePrefix(blobRequest));
                sut.EnqueueBlobDeletePrefix(blobRequest).HasError<ServiceUnavailableError>().ShouldBeTrue();
                (await StorageMaintenanceTestHost.CompleteAsync(documentWorker.EnqueueDeleteByQuery(documentRequest))).IsSuccess.ShouldBeTrue();
                active.IsCompleted.ShouldBeFalse();
                release.TrySetResult();
                (await active).IsSuccess.ShouldBeTrue();
                (await waiting).IsSuccess.ShouldBeTrue();
            }
        }
        finally
        {
            release.TrySetResult();
            await host.StopAsync();
        }
    }

    /// <summary>A document payload for testing named storage clients.</summary>
    /// <example><code>var report = new Report();</code></example>
    public sealed record Report;
}
