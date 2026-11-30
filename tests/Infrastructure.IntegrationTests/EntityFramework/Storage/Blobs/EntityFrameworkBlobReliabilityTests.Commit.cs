// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using Application.Storage;

public sealed partial class EntityFrameworkBlobReliabilityTests
{
    /// <summary>Verifies that acknowledgement failure cannot replay a properties update with the previous ETag.</summary>
    /// <example><code>await tests.UpdatePropertiesAsync_LostCommitAcknowledgement_IsIndeterminate("sqlite");</code></example>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    [InlineData("sqlite")]
    public Task UpdatePropertiesAsync_LostCommitAcknowledgement_IsIndeterminate(string engine)
    {
        var fault = new StorageReliabilityDatabase.CommitFault();
        return StorageReliabilityDatabase.RunAsync(engine, async (services, _) =>
        {
            var client = CreateClient(services);
            var sut = new RetryBlobStoreClientBehavior(client, new() { Attempts = 3, Backoff = TimeSpan.Zero });
            var key = new BlobKey("updates", "metadata");
            var original = await UploadAsync(client, key, [1, 2]);
            var started = fault.Started;
            var committed = fault.Committed;
            fault.LoseNextCommit = true;

            var result = await sut.UpdatePropertiesAsync(new()
            {
                Key = key,
                IfMatchETag = original.ETag,
                Properties = new() { ["reviewed"] = true }
            });

            result.HasError<BlobStoreIndeterminateOperationError>().ShouldBeTrue();
            result.HasError<BlobStoreConflictError>().ShouldBeFalse();
            fault.Started.ShouldBe(started + 1);
            fault.Committed.ShouldBe(committed + 1);
            var stored = Value(await client.GetPropertiesAsync(key));
            stored.ETag.ShouldNotBe(original.ETag);
            stored.ContentHash.ShouldBe(original.ContentHash);
            stored.Properties.Get<bool>("reviewed").ShouldBeTrue();
        }, interceptors: [fault]);
    }

    /// <summary>Verifies that replacement and batch items preserve an unacknowledged upload outcome.</summary>
    /// <example><code>await tests.UploadAsync_ReplacementAndBatchLostAcknowledgement_IsIndeterminate("sqlite");</code></example>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    [InlineData("sqlite")]
    public Task UploadAsync_ReplacementAndBatchLostAcknowledgement_IsIndeterminate(string engine)
    {
        var fault = new StorageReliabilityDatabase.CommitFault();
        return StorageReliabilityDatabase.RunAsync(engine, async (services, _) =>
        {
            var client = CreateClient(services);
            var sut = new RetryBlobStoreClientBehavior(client, new() { Attempts = 3, Backoff = TimeSpan.Zero });
            await CheckReplacementAsync(expired: false);
            await CheckReplacementAsync(expired: true);

            var batchKey = new BlobKey("uploads", "batch-unacknowledged");
            var siblingKey = new BlobKey("uploads", "batch-sibling");
            using var bytes = new MemoryStream([10]);
            using var siblingBytes = new MemoryStream([11]);
            var started = fault.Started;
            var committed = fault.Committed;
            fault.LoseNextCommit = true;

            var batch = Value(await sut.UploadManyAsync(
                [new() { Key = batchKey, Content = bytes, OverwriteMode = BlobOverwriteMode.FailIfExists },
                    new() { Key = siblingKey, Content = siblingBytes, OverwriteMode = BlobOverwriteMode.FailIfExists }],
                new() { MaxConcurrency = 1 }));

            batch.FailedCount.ShouldBe(1);
            batch.Items[0].Result.HasError<BlobStoreIndeterminateOperationError>().ShouldBeTrue();
            batch.Items[0].Result.HasError<BlobStoreConflictError>().ShouldBeFalse();
            batch.Items[1].Result.IsSuccess.ShouldBeTrue();
            fault.Started.ShouldBe(started + 2);
            fault.Committed.ShouldBe(committed + 2);
            Value(await client.DownloadBytesAsync(batchKey)).Bytes.ShouldBe(new byte[] { 10 });
            Value(await client.DownloadBytesAsync(siblingKey)).Bytes.ShouldBe(new byte[] { 11 });

            async Task CheckReplacementAsync(bool expired)
            {
                var key = new BlobKey("uploads", expired ? "expired" : "overwrite");
                var original = await UploadAsync(client, key, [1], expiresAt: expired ? DateTimeOffset.UtcNow.AddMinutes(-1) : null);
                using var replacement = new MemoryStream([8, 9]);
                var started = fault.Started;
                var committed = fault.Committed;
                fault.LoseNextCommit = true;

                var result = await sut.UploadAsync(new()
                {
                    Key = key,
                    Content = replacement,
                    IfMatchETag = expired ? null : original.ETag,
                    OverwriteMode = expired ? BlobOverwriteMode.FailIfExists : BlobOverwriteMode.Overwrite
                });

                result.HasError<BlobStoreIndeterminateOperationError>().ShouldBeTrue();
                result.HasError<BlobStoreConflictError>().ShouldBeFalse();
                fault.Started.ShouldBe(started + 1);
                fault.Committed.ShouldBe(committed + 1);
                var stored = Value(await client.DownloadBytesAsync(key));
                stored.Info.ETag.ShouldNotBe(original.ETag);
                stored.Bytes.ShouldBe(new byte[] { 8, 9 });
            }
        }, interceptors: [fault]);
    }

    /// <summary>Verifies idempotent retry of a delete while the original key remains absent.</summary>
    /// <example><code>await tests.DeleteAsync_LostCommitAcknowledgement_AlreadyAbsentSucceeds("sqlite");</code></example>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    [InlineData("sqlite")]
    public Task DeleteAsync_LostCommitAcknowledgement_AlreadyAbsentSucceeds(string engine)
    {
        var fault = new StorageReliabilityDatabase.CommitFault();
        var deletes = new BlobSaveFault();
        return StorageReliabilityDatabase.RunAsync(engine, async (services, _) =>
        {
            var client = CreateClient(services);
            var sut = new RetryBlobStoreClientBehavior(client, new() { Attempts = 3, Backoff = TimeSpan.Zero });
            var key = new BlobKey("deletes", "unacknowledged");
            var original = await UploadAsync(client, key, [1]);
            var committed = fault.Committed;
            fault.LoseNextCommit = true;

            var result = await sut.DeleteAsync(key, new() { IfMatchETag = original.ETag });

            result.IsSuccess.ShouldBeTrue();
            fault.Committed.ShouldBe(committed + 2);
            deletes.DeleteAttempts.ShouldBe(1);
            Value(await client.ExistsAsync(key)).ShouldBeFalse();
            var recreated = await UploadAsync(client, key, [2]);
            (await sut.DeleteAsync(key, new() { IfMatchETag = original.ETag })).HasError<BlobStoreConflictError>().ShouldBeTrue();
            Value(await client.GetPropertiesAsync(key)).ETag.ShouldBe(recreated.ETag);
        }, interceptors: [fault, deletes]);
    }
}
