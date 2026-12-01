// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

[UnitTest("Application")]
public sealed class InMemoryBlobStoreProviderContractTests : BlobStoreProviderContractTests
{
    protected override string ProviderName => InMemoryBlobStoreProvider.ProviderName;

    protected override IBlobStoreProvider CreateProvider(BlobStoreOptions options = null) =>
        new InMemoryBlobStoreProvider(options: options);

    [Fact]
    public async Task DownloadAsync_WhenClockReachesExpiration_HidesEntryUntilReplacement()
    {
        var start = new DateTimeOffset(2026, 7, 16, 10, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        var context = new InMemoryBlobStoreContext();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddBlobStorage().WithInMemoryClient("memory", contextFactory: _ => context);
        using var serviceProvider = services.BuildServiceProvider();
        var sut = serviceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("memory");
        var key = new BlobKey("reports", "expiry.txt");
        var expires = start.AddMinutes(1);
        var uploaded = await sut.UploadAsync(new()
        {
            Key = key,
            Content = new MemoryStream([1]),
            ExpiresAt = expires.ToOffset(TimeSpan.FromHours(2))
        });
        uploaded.Value.CreatedAt.ShouldBe(start);

        clock.Advance(expires - start - TimeSpan.FromTicks(1));
        var download = await sut.DownloadAsync(key);
        download.IsSuccess.ShouldBeTrue();
        await download.Value.DisposeAsync();

        clock.Advance(TimeSpan.FromTicks(1));
        (await sut.DownloadAsync(key)).HasError<BlobStoreNotFoundError>().ShouldBeTrue();
        (await sut.GetPropertiesAsync(key)).HasError<BlobStoreNotFoundError>().ShouldBeTrue();
        (await sut.UpdatePropertiesAsync(new() { Key = key })).HasError<BlobStoreNotFoundError>().ShouldBeTrue();
        (await sut.ExistsAsync(key)).Value.ShouldBeFalse();
        context.TryGet(key, out var old).ShouldBeTrue();
        old.Info.ETag.ShouldBe(uploaded.Value.ETag);

        clock.Advance(TimeSpan.FromTicks(1));
        var replacement = await sut.UploadAsync(new()
        {
            Key = key,
            Content = new MemoryStream([2]),
            OverwriteMode = BlobOverwriteMode.FailIfExists
        });
        replacement.IsSuccess.ShouldBeTrue();
        replacement.Value.CreatedAt.ShouldBe(clock.GetUtcNow());
        replacement.Value.ETag.ShouldNotBe(uploaded.Value.ETag);
    }

    [Fact]
    public async Task SweepExpiredAsync_WithExpiredBlobs_DeletesExpiredOnly()
    {
        // Arrange
        var sut = new InMemoryBlobStoreProvider();
        var now = DateTimeOffset.UtcNow;
        var expired = new BlobKey("contracts", "retention/expired.txt");
        var future = new BlobKey("contracts", "retention/future.txt");
        await sut.UploadAsync(new StoredBlobUpload
        {
            Key = expired,
            Content = new MemoryStream([1]),
            ExpiresAt = now.AddMinutes(-1)
        });
        await sut.UploadAsync(new StoredBlobUpload
        {
            Key = future,
            Content = new MemoryStream([2]),
            ExpiresAt = now.AddMinutes(1)
        });

        // Act
        var result = await sut.SweepExpiredAsync(new BlobRetentionSweepRequest
        {
            StoreName = "memory",
            ProviderName = InMemoryBlobStoreProvider.ProviderName,
            ExpiresOnOrBefore = now,
            BatchSize = 10,
            MaxBatches = 2
        });
        var expiredExists = await sut.ExistsAsync(expired);
        var futureExists = await sut.ExistsAsync(future);

        // Assert
        result.IsSuccess.ShouldBeTrue(string.Join(Environment.NewLine, result.Errors.Select(e => e.Message)));
        result.Value.DeletedCount.ShouldBe(1);
        result.Value.DeletedKeys.ShouldBe([expired]);
        result.Value.BatchCount.ShouldBe(1);
        expiredExists.Value.ShouldBeFalse();
        futureExists.Value.ShouldBeTrue();
    }

    [Fact]
    public async Task BlobStorageMaintenanceService_QueuesSweepUsingRegisteredRetentionProvider()
    {
        // Arrange
        var context = new InMemoryBlobStoreContext();
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 7, 16, 10, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        var applicationLifetime = Substitute.For<IHostApplicationLifetime>();
        applicationLifetime.ApplicationStarted.Returns(new CancellationToken(canceled: true));
        services.AddSingleton(applicationLifetime);
        services.AddStoragePermalinks().UseInMemory();
        services.AddBlobStorage()
            .WithMaintenanceService(o => o.AutomaticSweeps(false).BatchSize(10).MaxBatchesPerStore(1))
            .WithInMemoryClient("memory", contextFactory: _ => context)
            .WithPermalinks("memory");
        using var serviceProvider = services.BuildServiceProvider();
        var client = serviceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("memory");
        var key = new BlobKey("contracts", "retention/service.txt");
        await client.UploadAsync(new BlobUpload
        {
            Key = key,
            Content = new MemoryStream([1]),
            ExpiresAt = timeProvider.GetUtcNow().AddMinutes(-1)
        });
        var queue = serviceProvider.GetRequiredService<StoragePermalinkChangeQueue>();
        while (queue.Reader.TryRead(out _)) { }

        // Act
        var worker = serviceProvider.GetRequiredService<BlobStorageMaintenanceService>();
        await worker.StartAsync(CancellationToken.None);
        Result<BlobRetentionSweepSummary> result;
        try
        {
            await StorageMaintenanceTestHost.WaitUntilAsync(() => worker.GetStatus().IsRunning);
            result = await StorageMaintenanceTestHost.CompleteAsync(
                serviceProvider.GetRequiredService<IBlobStorageMaintenanceQueue>().EnqueueRetentionSweep());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var exists = await client.ExistsAsync(key);

        // Assert
        result.IsSuccess.ShouldBeTrue(string.Join(Environment.NewLine, result.Errors.Select(e => e.Message)));
        result.Value.SupportedClientCount.ShouldBe(1);
        result.Value.DeletedCount.ShouldBe(1);
        exists.Value.ShouldBeFalse();
        queue.Reader.TryRead(out var notification).ShouldBeTrue();
        notification.ChangeKind.ShouldBe(StorageResourceChangeKind.Deleted);
        notification.Location.ShouldBe(StorageResourceLocation.ForBlob("memory", key));
        notification.OccurredAt.ShouldBe(timeProvider.GetUtcNow());
    }
}
