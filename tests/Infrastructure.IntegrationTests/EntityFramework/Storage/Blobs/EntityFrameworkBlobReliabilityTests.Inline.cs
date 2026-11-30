// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Diagnostics;
using Application.Storage;
using Infrastructure.EntityFramework.Storage;
using Microsoft.Extensions.DependencyInjection;

public sealed partial class EntityFrameworkBlobReliabilityTests
{
    /// <summary>Checks that a SQL Server inline download pairs metadata with the same version's bytes.</summary>
    /// <example><code>$env:BDK_BLOB_INLINE_STRESS = "1"; dotnet test --filter FullyQualifiedName~DownloadAsync_ConcurrentInlineOverwrite</code></example>
    [InlineReadStressTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DownloadAsync_ConcurrentInlineOverwrite_KeepsContentHashAndBytesTogether(bool snapshot) =>
        StorageReliabilityDatabase.RunAsync("sqlserver", async (services, connectionString) =>
        {
            var sqlVersion = await SetReadCommittedSnapshotAsync(connectionString, snapshot);
            var setting = snapshot ? "ON" : "OFF";

            var provider = new EntityFrameworkBlobStoreProvider<StorageReliabilityDatabase.Context>(
                services.GetRequiredService<IServiceScopeFactory>(), new BlobStoreOptions { ChunkSize = 1024 });
            var sut = new BlobStoreClient("reliability", provider);
            var key = new BlobKey("stress", "inline");
            var contents = new[] { Enumerable.Repeat((byte)0x29, 1024).ToArray(), Enumerable.Repeat((byte)0xf2, 1024).ToArray() };
            var hashes = contents.Select(bytes => BlobContentHash.Prefix + HashHelper.ComputeSha256(bytes)).ToArray();
            await UploadAsync(sut, key, contents[0]);

            using var duration = new CancellationTokenSource();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writes = 0;
            var transientWrites = 0;
            var transientReads = 0;
            var reads = new int[16];
            var writer = Task.Run(async () =>
            {
                await start.Task;
                for (var version = 1; !duration.IsCancellationRequested; version = 1 - version)
                {
                    using var stream = new MemoryStream(contents[version], writable: false);
                    var result = await sut.UploadAsync(new()
                    {
                        Key = key, Content = stream, ExpectedContentHash = hashes[version]
                    }, duration.Token);
                    if (result.Errors.OfType<BlobStoreProviderError>().Any(error => error.IsTransient))
                        transientWrites++;
                    else
                    {
                        Value(result).ContentHash.ShouldBe(hashes[version]);
                        writes++;
                    }
                }
            });
            var readers = Enumerable.Range(0, reads.Length).Select(reader => Task.Run(async () =>
            {
                await start.Task;
                while (!duration.IsCancellationRequested)
                {
                    var result = await sut.DownloadBytesAsync(key, duration.Token);
                    if (result.Errors.OfType<BlobStoreProviderError>().Any(error => error.IsTransient))
                        Interlocked.Increment(ref transientReads);
                    else
                    {
                        var download = Value(result);
                        download.Info.Length.ShouldBe(1024);
                        download.Bytes.Length.ShouldBe(1024);
                        download.Info.ContentHash.ShouldBe(BlobContentHash.Prefix + HashHelper.ComputeSha256(download.Bytes));
                        reads[reader]++;
                    }
                }
            })).ToArray();

            var elapsed = Stopwatch.StartNew();
            duration.CancelAfter(TimeSpan.FromSeconds(60));
            start.SetResult();
            try
            {
                await Task.WhenAll([writer, .. readers]);
            }
            catch (OperationCanceledException) when (duration.IsCancellationRequested)
            {
            }
            finally
            {
                this.output.WriteLine($"SQL Server {sqlVersion} RCSI={setting} elapsed={elapsed.Elapsed.TotalSeconds:F1}s " +
                    $"writes={writes} reads={reads.Sum()} minReadsPerReader={reads.Min()} transientWrites={transientWrites} transientReads={transientReads}");
            }

            writes.ShouldBeGreaterThan(0);
            reads.Min().ShouldBeGreaterThan(0);
        });

    private sealed class InlineReadStressTheoryAttribute : TheoryAttribute
    {
        /// <summary>Skips the inline stress theory unless the caller opts in.</summary>
        /// <example><code>$env:BDK_BLOB_INLINE_STRESS = "1"</code></example>
        public InlineReadStressTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("BDK_BLOB_INLINE_STRESS") != "1")
                this.Skip = "Set BDK_BLOB_INLINE_STRESS=1 to run the 60-second SQL Server scenarios.";
        }
    }
}
