// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Application.Storage;
using Infrastructure.EntityFramework;
using Infrastructure.EntityFramework.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static StorageUsageProofScope;

/// <summary>Runs opt-in native sampling and foreground-impact acceptance gates on disposable engines.</summary>
/// <example><code>BDK_STORAGE_USAGE_PROOF=1 dotnet test --filter Category=StorageUsageScale</code></example>
[Collection("Storage usage scale")]
public sealed class StorageUsagePerformanceTests(ITestOutputHelper output)
{
    /// <summary>Verifies native sampling scale and foreground impact records qualified profile.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~NativeSampling_ScaleAndForegroundImpact_RecordsQualifiedProfile</code></example>
    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [Trait("Category", "StorageUsageScale")]
    public async Task NativeSampling_ScaleAndForegroundImpact_RecordsQualifiedProfile(string engine)
    {
        Skip.If(Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_PROOF") != "1", "Set BDK_STORAGE_USAGE_PROOF=1 to run disposable database scale proof.");
        var target = Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_TARGET");
        Skip.If(!string.IsNullOrEmpty(target) && target != engine, "This engine was not selected for qualification.");
        await using var proof = await CreateAsync(engine, scale: true, metrics: true);
        var results = new List<ScaleResult>();
        var full = Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_SMOKE") != "1";
        var windows = full ? StorageUsagePerformanceWindows.FromEnvironment() : new StorageUsagePerformanceWindows("smoke", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
        var scales = full ? new[] { 10_000, 100_000, 1_000_000 } : [10_000];
        var qualified = true;
        foreach (var heavy in new[] { false, true })
        {
            foreach (var count in scales)
            {
                var selectedStage = Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_DIAGNOSTIC_STAGE");
                if (!string.IsNullOrEmpty(selectedStage) && selectedStage != count + ":" + (heavy ? "wide" : "normal")) continue;
                var stageWindows = windows.ForStage(count, heavy);
                await ProgressAsync(engine, new { engine, count, heavy, phase = "seeding" });
                output.WriteLine($"Seeding {engine}: {count} per feature, metadataHeavy={heavy}");
                await StorageUsageScaleFixture.SeedAsync(proof, count, heavy);
                var io = await this.MeasureIoAsync(proof);
                var comparisons = new List<Comparison>();
                if (full && qualified && io.All(item => item.LogicalPages <= 512 && item.NativeSamplingSucceeded))
                {
                    for (var repeat = 0; repeat < 3; repeat++)
                    {
                        output.WriteLine($"Measuring {engine}: {count}, metadataHeavy={heavy}, repeat={repeat + 1}");
                        // Counterbalance process warm-up and backend drift across paired windows.
                        var collectionFirst = repeat % 2 != 0;
                        await ProgressAsync(engine, new { engine, count, heavy, phase = collectionFirst ? "collecting" : "baseline", repeat });
                        var first = await RunWorkloadAsync(proof, count, heavy, collectionFirst, stageWindows.Warmup, stageWindows.Measured);
                        await ProgressAsync(engine, new { engine, count, heavy, phase = collectionFirst ? "baseline" : "collecting", repeat });
                        var second = await RunWorkloadAsync(proof, count, heavy, !collectionFirst, stageWindows.Warmup, stageWindows.Measured);
                        comparisons.Add(collectionFirst ? new(second, first) : new(first, second));
                    }
                }

                if (!full)
                {
                    var baseline = await RunWorkloadAsync(proof, count, heavy, false, stageWindows.Warmup, stageWindows.Measured);
                    var collecting = await RunWorkloadAsync(proof, count, heavy, true, stageWindows.Warmup, stageWindows.Measured);
                    baseline.Errors.ShouldBe(0);
                    collecting.Errors.ShouldBe(0);
                }

                var p95 = comparisons.Count > 0 && Median(comparisons.Select(value => value.WithCollection.P95)) - Median(comparisons.Select(value => value.Baseline.P95)) <= Math.Max(2, Median(comparisons.Select(value => value.Baseline.P95)) * .05);
                var p99 = comparisons.Count > 0 && Median(comparisons.Select(value => value.WithCollection.P99)) - Median(comparisons.Select(value => value.Baseline.P99)) <= Math.Max(5, Median(comparisons.Select(value => value.Baseline.P99)) * .1);
                var enoughOperations = comparisons.All(value => stageWindows.HasEnoughOperations(value.Baseline.OperationsPerSecond) && stageWindows.HasEnoughOperations(value.WithCollection.OperationsPerSecond));
                var passed = enoughOperations && io.All(item => item.LogicalPages <= 512 && item.ReturnedRows <= 4096 && item.MetadataBytes <= 2097152 && item.NativeSamplingSucceeded) && p95 && p99
                    && comparisons.All(value => value.Baseline.Errors == 0 && value.WithCollection.Errors == 0 && value.WithCollection.WriterWaitSamples == 0 && value.WithCollection.Attempts >= 10
                        && value.WithCollection.NativeCaptureFailures == 0 && value.WithCollection.DurableCaptures >= 10 && value.WithCollection.DurableFlushes >= 1
                        && value.WithCollection.DurableCapturedRecords > 0 && value.WithCollection.DurableAcceptedRecords > 0 && value.WithCollection.DurableWriteBatches >= 1);
                qualified &= passed;
                results.Add(new(count, heavy, io, comparisons, passed, stageWindows.Profile, stageWindows.Warmup.TotalSeconds, stageWindows.Measured.TotalSeconds));
                await WriteAsync(engine, new { engine, sourceCommit = Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_COMMIT"), seed = StorageUsageScaleFixture.Seed, engineVersion = proof.EngineVersion, cpuCount = Environment.ProcessorCount, runtime = Environment.Version.ToString(), collectorNodes = 2, nativeCollectionIntervalSeconds = 1, durableCaptureIntervalSeconds = 1, durableFlushIntervalSeconds = 10, windowProfile = windows.ProfileLabel, warmupSeconds = windows.ProfileLabel == "mixed" ? (double?)null : windows.Warmup.TotalSeconds, measuredSeconds = windows.ProfileLabel == "mixed" ? (double?)null : windows.Measured.TotalSeconds, defaultWindowProfile = windows.Profile, defaultWarmupSeconds = windows.Warmup.TotalSeconds, defaultMeasuredSeconds = windows.Measured.TotalSeconds, extendedStages = windows.ExtendedStages, repeats = 3, foregroundWorkers = 8, counterbalanced = true, full, qualified = false, profilePending = true, results });
                // A failed I/O gate disqualifies this scoped profile; don't spend foreground windows on an invalid access path.
                if (io.Any(item => item.LogicalPages > 512)) break;
            }
        }

        foreach (var heavy in new[] { false, true })
        {
            foreach (var feature in new[] { StorageUsageFeature.Blobs, StorageUsageFeature.Documents })
            {
                var smaller = results.FirstOrDefault(value => value.Count == 100_000 && value.MetadataHeavy == heavy)?.Io.Where(value => value.Feature == feature).Select(value => value.LogicalPages).ToArray();
                var larger = results.FirstOrDefault(value => value.Count == 1_000_000 && value.MetadataHeavy == heavy)?.Io.Where(value => value.Feature == feature).Select(value => value.LogicalPages).ToArray();
                qualified &= smaller is { Length: > 0 } && larger is { Length: > 0 } && Median(larger.Select(value => (double)value)) <= 2 * Median(smaller.Select(value => (double)value)) + 64;
            }
        }

        await WriteAsync(engine, new { engine, sourceCommit = Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_COMMIT"), seed = StorageUsageScaleFixture.Seed, engineVersion = proof.EngineVersion, cpuCount = Environment.ProcessorCount, runtime = Environment.Version.ToString(), collectorNodes = 2, nativeCollectionIntervalSeconds = 1, durableCaptureIntervalSeconds = 1, durableFlushIntervalSeconds = 10, windowProfile = windows.ProfileLabel, warmupSeconds = windows.ProfileLabel == "mixed" ? (double?)null : windows.Warmup.TotalSeconds, measuredSeconds = windows.ProfileLabel == "mixed" ? (double?)null : windows.Measured.TotalSeconds, defaultWindowProfile = windows.Profile, defaultWarmupSeconds = windows.Warmup.TotalSeconds, defaultMeasuredSeconds = windows.Measured.TotalSeconds, extendedStages = windows.ExtendedStages, repeats = 3, foregroundWorkers = 8, counterbalanced = true, full, qualified, unavailableReason = full ? null : "smoke-only-foreground-gate-unavailable", results });
        // Catalog-only is an accepted product outcome when scoped qualification fails.
        results.ShouldNotBeEmpty();
        results.SelectMany(value => value.Io).ShouldAllBe(value => value.CatalogAvailable);
    }

    private async Task<IReadOnlyList<IoResult>> MeasureIoAsync(StorageUsageProofScope proof)
    {
        var results = new List<IoResult>();
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        await context.Database.OpenConnectionAsync();
        var connection = context.Database.GetDbConnection();
        var options = new StorageUsageCollectionOptions();
        foreach (var feature in new[] { StorageUsageFeature.Blobs, StorageUsageFeature.Documents })
        {
            var map = StorageUsageTableMap.Create(context.Model, feature);
            var description = (await proof.Services.GetServices<IStorageUsageProvider>().SingleAsync(feature)).Value;
            for (var repeat = 0; repeat < 7; repeat++)
            {
                var allocationBefore = GC.GetTotalAllocatedBytes();
                var timer = Stopwatch.StartNew();
                var capture = await CaptureAsync(proof.Engine, connection, map, description, options, CancellationToken.None);
                var elapsed = timer.Elapsed.TotalMilliseconds;
                var allocations = GC.GetTotalAllocatedBytes() - allocationBefore;
                await using var pages = connection.CreateCommand();
                pages.CommandText = proof.Engine == "postgres"
                    ? "SELECT pg_relation_size(c.oid) / current_setting('block_size')::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = @table"
                    : "SELECT SUM(in_row_data_page_count) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(@table) AND index_id < 2";
                StorageUsageReader.Parameter(pages, "@schema", map.Items.Schema);
                StorageUsageReader.Parameter(pages, "@table", proof.Engine == "postgres" ? map.Items.Table : SqlServerStorageUsageReader.Quote(map.Items.Schema) + "." + SqlServerStorageUsageReader.Quote(map.Items.Table));
                var pageCount = Convert.ToInt64(await pages.ExecuteScalarAsync());
                var percent = StorageUsageReader.SamplePercent(pageCount, options);
                var sql = proof.Engine == "postgres" ? PostgresStorageUsageReader.SampleSql(map, percent, options.MaxSampleRows) : SqlServerStorageUsageReader.SampleSql(map, percent, options.MaxSampleRows);
                await using var explain = connection.CreateCommand();
                explain.CommandText = proof.Engine == "postgres" ? "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql : "SET STATISTICS XML ON; " + sql + " SET STATISTICS XML OFF;";
                var plan = new List<string>();
                await using (var reader = await explain.ExecuteReaderAsync())
                {
                    do { while (await reader.ReadAsync()) if (reader.FieldCount == 1 && !reader.IsDBNull(0)) plan.Add(reader.GetValue(0).ToString()); } while (await reader.NextResultAsync());
                }

                var raw = string.Join("\n", plan);
                long logical, physical;
                if (proof.Engine == "postgres")
                {
                    using var json = JsonDocument.Parse(raw);
                    var root = json.RootElement[0].GetProperty("Plan");
                    logical = ReadNumber(root, "Shared Hit Blocks") + ReadNumber(root, "Shared Read Blocks");
                    physical = ReadNumber(root, "Shared Read Blocks");
                    raw.ShouldContain("Sample Scan");
                }
                else
                {
                    var xml = XDocument.Parse(raw);
                    var counters = xml.Descendants().Where(element => element.Name.LocalName == "RunTimeCountersPerThread").ToArray();
                    logical = counters.Sum(value => (long?)value.Attribute("ActualLogicalReads") ?? 0) + counters.Sum(value => (long?)value.Attribute("ActualLobLogicalReads") ?? 0);
                    physical = counters.Sum(value => (long?)value.Attribute("ActualPhysicalReads") ?? 0) + counters.Sum(value => (long?)value.Attribute("ActualLobPhysicalReads") ?? 0);
                    explain.CommandText = "SET STATISTICS XML OFF";
                    await explain.ExecuteNonQueryAsync();
                }

                var metadata = capture.Sample.Sum(value => System.Text.Encoding.UTF8.GetByteCount(value.Scope) + 16L);
                results.Add(new(feature, repeat, elapsed, logical, physical, capture.Sample.Count, metadata, allocations, capture.PhysicalSize.TotalBytes.HasValue, raw,
                    NativeSamplingSucceeded(capture), capture.Descriptor.Capabilities.SupportsSampling, capture.State.ToString(), capture.ReasonCode, capture.SampleComplete));
            }
        }

        return results;
    }

    private static async Task<WorkloadResult> RunWorkloadAsync(StorageUsageProofScope proof, int count, bool heavy, bool collect, TimeSpan warmup, TimeSpan duration)
    {
        await using var nodes = new StorageUsageResourceLoadScope(proof);
        using var stop = new CancellationTokenSource(warmup + duration);
        var timer = Stopwatch.StartNew();
        var cpuAt = Process.GetCurrentProcess().TotalProcessorTime;
        var allocatedAt = GC.GetTotalAllocatedBytes();
        var samples = new System.Collections.Concurrent.ConcurrentBag<double>();
        var errors = 0;
        var attempts = 0;
        var nativeCaptureFailures = 0;
        var writerWaits = 0;
        var progressCounter = 0;
        var collections = new System.Collections.Concurrent.ConcurrentBag<double>();
        var workers = Enumerable.Range(0, 8).Select(async worker =>
        {
            var random = new Random(StorageUsageScaleFixture.Seed + worker);
            var scopes = proof.Services.GetRequiredService<IServiceScopeFactory>();
            var documents = new EntityFrameworkDocumentStoreProvider<UsageContext>(scopes);
            var blobs = new EntityFrameworkBlobStoreProvider<UsageContext>(scopes);
            while (!stop.IsCancellationRequested)
            {
                var index = 1104 + 8 * random.Next((count - 1104) / 8) + worker;
                if (index % 10 == 0) continue;
                var isBlob = random.Next(2) == 0;
                var write = random.Next(100) >= 80;
                var started = Stopwatch.GetTimestamp();
                var measured = timer.Elapsed >= warmup;
                try
                {
                    IResult result;
                    if (isBlob)
                    {
                        var key = new BlobKey(StorageUsageScaleFixture.Container(index, heavy), "item-" + index);
                        if (write) result = await blobs.UpdatePropertiesAsync(new() { Key = key, ContentType = ContentType.BIN }, stop.Token);
                        else
                        {
                            var read = await blobs.DownloadAsync(key, stop.Token);
                            result = read;
                            if (read.IsSuccess) { await using var stream = read.Value.Content; await stream.CopyToAsync(Stream.Null, stop.Token); }
                        }
                    }
                    else
                    {
                        var type = new DocumentTypeIdentity(StorageUsageScaleFixture.Types[index % 8]);
                        var key = new DocumentKey("archive", "item-" + index);
                        result = write ? await documents.UpdatePropertiesAsync(type, new(key), null, true, stop.Token) : await documents.GetAsync(type, key, DateTimeOffset.UtcNow, stop.Token);
                    }

                    if (measured && !stop.IsCancellationRequested && result.IsFailure) Interlocked.Increment(ref errors);
                }
                catch (Exception exception) when (stop.IsCancellationRequested && (exception is OperationCanceledException or DbException or InvalidOperationException)) { break; }
                catch (Exception) { if (measured && !stop.IsCancellationRequested) Interlocked.Increment(ref errors); }

                if (measured && !stop.IsCancellationRequested) samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }).ToArray();
        var collecting = Task.Run(async () =>
        {
            if (!collect) return;
            await using var scope = proof.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
            var template = context.Database.GetDbConnection();
            await using var connection = DbProviderFactories.GetFactory(template).CreateConnection();
            var builder = new DbConnectionStringBuilder { ConnectionString = template.ConnectionString };

            builder["Application Name"] = StorageUsageResourceLoadScope.CollectorApplicationName;
            connection.ConnectionString = builder.ConnectionString;
            await connection.OpenAsync(stop.Token);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    foreach (var feature in new[] { StorageUsageFeature.Blobs, StorageUsageFeature.Documents })
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(10));
                        var measured = timer.Elapsed >= warmup;
                        var watch = Stopwatch.StartNew();
                        var map = StorageUsageTableMap.Create(context.Model, feature);
                        var descriptor = (await proof.Services.GetServices<IStorageUsageProvider>().SingleAsync(feature)).Value;
                        var authority = await nodes.AcquireAsync(descriptor, timeout.Token);
                        var capture = await CaptureAsync(proof.Engine, connection, map, descriptor, new(), timeout.Token);
                        await nodes.PublishAsync(capture with { CompletedAt = DateTimeOffset.UtcNow }, authority, measured, timeout.Token);
                        if (measured && !stop.IsCancellationRequested)
                        {
                            Interlocked.Increment(ref attempts);
                            if (!NativeSamplingSucceeded(capture)) Interlocked.Increment(ref nativeCaptureFailures);
                            collections.Add(watch.Elapsed.TotalMilliseconds);
                        }
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
                }
                catch (Exception exception) when (stop.IsCancellationRequested && (exception is OperationCanceledException or DbException or InvalidOperationException)) { break; }
            }
        });
        var monitor = Task.Run(async () =>
        {
            await using var scope = proof.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
            await context.Database.OpenConnectionAsync(stop.Token);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await using var command = context.Database.GetDbConnection().CreateCommand();
                    command.CommandText = proof.Engine == "postgres"
                        ? "SELECT COUNT(*) FROM pg_stat_activity a WHERE a.datname = current_database() AND a.application_name NOT IN (@collector, @publisher) AND a.wait_event_type = 'Lock' AND EXISTS (SELECT 1 FROM pg_stat_activity c WHERE c.application_name IN (@collector, @publisher) AND c.pid = ANY(pg_blocking_pids(a.pid)))"
                        : "SELECT COUNT(*) FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.blocking_session_id JOIN sys.dm_exec_sessions victim ON victim.session_id = r.session_id WHERE s.program_name IN (@collector, @publisher) AND victim.program_name NOT IN (@collector, @publisher) AND r.wait_type LIKE 'LCK_M_%'";
                    StorageUsageReader.Parameter(command, "@collector", StorageUsageResourceLoadScope.CollectorApplicationName);
                    StorageUsageReader.Parameter(command, "@publisher", StorageUsageResourceLoadScope.PublisherApplicationName);
                    var waits = Convert.ToInt32(await command.ExecuteScalarAsync(stop.Token));
                    if (timer.Elapsed >= warmup) Interlocked.Add(ref writerWaits, waits);
                    if (++progressCounter % 100 == 0) await ProgressAsync(proof.Engine, new { engine = proof.Engine, count, heavy, phase = collect ? "collecting" : "baseline", elapsedSeconds = timer.Elapsed.TotalSeconds, observations = samples.Count, errors, attempts });
                    await Task.Delay(100, stop.Token);
                }
                catch (Exception exception) when (stop.IsCancellationRequested && (exception is OperationCanceledException or DbException or InvalidOperationException)) { break; }
            }
        });
        await Task.WhenAll(workers.Append(collecting).Append(monitor));
        var ordered = samples.Order().ToArray();
        double Percentile(double value) => ordered.Length == 0 ? 0 : ordered[Math.Min(ordered.Length - 1, (int)Math.Ceiling(ordered.Length * value) - 1)];
        return new(Percentile(.5), Percentile(.95), Percentile(.99), ordered.Length / duration.TotalSeconds, errors, writerWaits, attempts, collections.ToArray(), nodes.CaptureCount, nodes.FlushCount,
            nativeCaptureFailures, nodes.CapturedRecords, nodes.AcceptedRecords, nodes.WriteBatches,
            nodes.GetPublicationCosts(), (Process.GetCurrentProcess().TotalProcessorTime - cpuAt).TotalMilliseconds, GC.GetTotalAllocatedBytes() - allocatedAt);
    }

    private static bool NativeSamplingSucceeded(StorageUsageCapture capture) => capture.Descriptor.Capabilities.SupportsSampling
        && capture.State == StorageUsageState.Available && capture.SampleComplete && capture.ReasonCode is null;

    private static Task<StorageUsageCapture> CaptureAsync(string engine, DbConnection connection, StorageUsageTableMap map, StorageUsageProviderDescriptor descriptor, StorageUsageCollectionOptions options, CancellationToken token) => engine == "postgres"
        ? new PostgresStorageUsageReader().CaptureAsync(connection, map, descriptor, options, new() { ScopedSamplingVerified = true }, token)
        : new SqlServerStorageUsageReader().CaptureAsync(connection, map, descriptor, options, new() { ScopedSamplingVerified = true }, token);

    private static long ReadNumber(JsonElement value, string name) => value.TryGetProperty(name, out var property) ? property.GetInt64() : 0;

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return ordered.Length == 0 ? 0 : ordered[ordered.Length / 2];
    }

    private static async Task ProgressAsync(string engine, object value)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/storage-usage"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, engine + "-scale-progress.json"), JsonSerializer.Serialize(value));
    }

    private static async Task WriteAsync(string engine, object value)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/storage-usage"));
        Directory.CreateDirectory(root);
        var diagnostic = Environment.GetEnvironmentVariable("BDK_STORAGE_USAGE_DIAGNOSTIC_STAGE");
        var suffix = string.IsNullOrEmpty(diagnostic) ? string.Empty : "-diagnostic-" + diagnostic.Replace(':', '-');
        await File.WriteAllTextAsync(Path.Combine(root, engine + suffix + "-scale.json"), JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed record IoResult(StorageUsageFeature Feature, int Repeat, double Milliseconds, long LogicalPages, long PhysicalPages, int ReturnedRows, long MetadataBytes, long AllocatedBytes, bool CatalogAvailable, string Plan,
        bool NativeSamplingSucceeded, bool SupportsSampling, string State, string ReasonCode, bool SampleComplete);

    private sealed record WorkloadResult(double P50, double P95, double P99, double OperationsPerSecond, int Errors, int WriterWaitSamples, int Attempts, double[] CollectionMilliseconds, int DurableCaptures, int DurableFlushes,
        int NativeCaptureFailures, long DurableCapturedRecords, long DurableAcceptedRecords, int DurableWriteBatches, object PublicationCosts, double ProcessCpuMilliseconds, long ProcessAllocatedBytes);

    private sealed record Comparison(WorkloadResult Baseline, WorkloadResult WithCollection);

    private sealed record ScaleResult(int Count, bool MetadataHeavy, IReadOnlyList<IoResult> Io, IReadOnlyList<Comparison> Runs, bool Passed, string WindowProfile, double WarmupSeconds, double MeasuredSeconds);
}

/// <summary>Serializes the expensive scale fixtures to avoid cross-engine benchmark interference.</summary>
/// <example><code>[Collection("Storage usage scale")]</code></example>
[CollectionDefinition("Storage usage scale", DisableParallelization = true)]
public sealed class StorageUsageScaleCollection;

/// <summary>Selects a registered physical feature adapter without item enumeration.</summary>
/// <example><code>var result = await providers.SingleAsync(StorageUsageFeature.Documents);</code></example>
public static class StorageUsageProofProviderExtensions
{
    /// <summary>Resolves one descriptor for the selected feature.</summary>
    /// <example><code>var result = await providers.SingleAsync(StorageUsageFeature.Documents);</code></example>
    public static async Task<Result<StorageUsageProviderDescriptor>> SingleAsync(this IEnumerable<IStorageUsageProvider> providers, StorageUsageFeature feature)
    {
        foreach (var provider in providers)
        {
            var descriptor = await provider.DescribeAsync();
            if (descriptor.IsSuccess && descriptor.Value.Feature == feature) return descriptor;
        }

        throw new InvalidOperationException("Usage proof adapter is missing.");
    }
}
