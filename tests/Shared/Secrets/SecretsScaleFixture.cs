// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Tests.Secrets;

using System.Diagnostics;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using Shouldly;

/// <summary>Records command counts and access evidence from one untimed execution of a workload.</summary>
/// <example><code>var rows = evidence.RowsExamined;</code></example>
public sealed record SecretScaleEvidence(int DatabaseCalls, long RowsExamined, string CountingMethod, IReadOnlyList<string> Plans);

/// <summary>Qualifies managed store operations separately from synthetic fixture construction.</summary>
/// <example><code>dotnet test --filter Category=SecretsScale</code></example>
public static class SecretsScaleFixture
{
    private const int PageSize = 32;
    private const int BatchSize = 10;
    private const int Samples = 20;

    /// <summary>Gets the deterministic start of the expiration window used by all four engines.</summary>
    /// <example><code>var expires = SecretsScaleFixture.Epoch.AddMinutes(id);</code></example>
    public static DateTimeOffset Epoch { get; } = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Produces sorted names with an unrelated prefix before the measured range.</summary>
    /// <example><code>var key = SecretsScaleFixture.Name(9001, 10000);</code></example>
    public static string Name(int id, int count) => $"{(id <= count / 10 ? "Other" : "Shipping")}-{id:D6}";

    /// <summary>Runs each workload with a warmup, a plan capture and twenty independent timing samples.</summary>
    /// <example><code>await SecretsScaleFixture.RunAsync("sqlite", 10000, store, expiry, inspect, verify);</code></example>
    public static async Task RunAsync(string engine, int count, ManagedSecretStore sut,
        Func<DateTimeOffset, DateTimeOffset, int, Task<IReadOnlyList<string>>> expiry,
        Func<string, Func<Task>, Task<SecretScaleEvidence>> inspect,
        Func<Task<IReadOnlyDictionary<string, long>>> verify,
        CancellationToken cancellationToken = default)
    {
        var repository = sut.Repository;
        var hit = Name(count - 1, count);
        var replacement = Name(count, count);
        var results = new List<Measurement>();
        var timer = Stopwatch.StartNew();
        var summary = (await sut.GetEncryptionSummaryAsync(cancellationToken)).Value;
        var countDuration = timer.Elapsed.TotalMilliseconds;
        var timedMigrationMilliseconds = 0d;
        summary.Plaintext.ShouldBe(5L * count);
        summary.ByKey.ShouldBeEmpty();

        // Only explicit migration admits a plaintext fixture row. Measure a real encrypted lookup.
        var source = (await repository.ReadAsync(SecretNames.Normalize(hit), null, cancellationToken)).Value;
        var decoded = await sut.Encryption.DecodeAsync(source, true, cancellationToken);
        var protectedHit = await sut.Encryption.ProtectAsync(decoded.Value, cancellationToken);
        (await repository.ReplacePayloadAsync(source, protectedHit.Value, cancellationToken)).IsSuccess.ShouldBeTrue();

        // Walk once outside the timed probes. The measured request starts beyond 80% of all names.
        string deep = null;
        for (var offset = 0; offset < count * 8 / 10; offset += 1000)
        {
            var page = await sut.ListAsync(new("Shipping-", 1000, deep), cancellationToken);
            page.Value.Items.Count.ShouldBe(1000);
            deep = page.Value.ContinuationToken;
            deep.ShouldNotBeNullOrEmpty();
        }

        await MeasureAsync("hit", async () =>
        {
            var result = await sut.ReadAsync(hit, cancellationToken);
            result.Value.Info.Version.ShouldBe("5");
            result.Value.Reveal().ShouldBe("value"u8.ToArray());
        });

        await MeasureAsync("miss", async () =>
        {
            SecretFailure.Code(await sut.ReadAsync("Shipping-999999", cancellationToken)).ShouldBe("SecretMissing");
        });

        await MeasureAsync("replacement", async () =>
        {
            var result = await sut.SetAsync(SecretRecord.FromText(replacement, "replacement"), null, cancellationToken);
            result.IsSuccess.ShouldBeTrue();
        });
        (await sut.ListVersionsAsync(replacement, new(), cancellationToken)).Value.Items.Count.ShouldBe(5);

        await MeasureAsync("first-page", () => PageAsync(null, count / 10 + 1));
        await MeasureAsync("deep-page", () => PageAsync(deep, count * 9 / 10 + 1));
        await MeasureAsync("history", async () =>
        {
            var history = await sut.ListVersionsAsync(hit, new(), cancellationToken);
            history.Value.Items.Select(x => x.Version).ShouldBe(["5", "4", "3", "2", "1"]);
            history.Value.Items.Count(x => x.IsBinary).ShouldBe(2);
        });

        var firstExpiry = count * 8 / 10;
        await MeasureAsync("expiry", async () =>
        {
            var names = await expiry(Epoch.AddMinutes(firstExpiry), Epoch.AddMinutes(firstExpiry + 64), PageSize);
            names.Count.ShouldBe(PageSize);
            names[0].ShouldBe(Name(firstExpiry, count));
        });

        // Use the same immutable cursor, encryption policy and conditional writes as the migration worker.
        var cursor = (await repository.ReadBatchAsync(null, BatchSize, cancellationToken)).Value.ContinuationToken;
        var migrated = 0;
        await MeasureAsync("encryption-batch", async () =>
        {
            var batch = (await repository.ReadBatchAsync(cursor, BatchSize, cancellationToken)).Value;
            batch.Items.Count.ShouldBe(BatchSize);
            foreach (var previous in batch.Items)
            {
                previous.Encrypted.ShouldBeFalse();
                var value = (await sut.Encryption.DecodeAsync(previous, true, cancellationToken)).Value;
                var encrypted = (await sut.Encryption.ProtectAsync(value, cancellationToken)).Value;
                encrypted.Encrypted.ShouldBeTrue();
                (await repository.ReplacePayloadAsync(previous, encrypted, cancellationToken)).IsSuccess.ShouldBeTrue();
                migrated++;
            }

            cursor = batch.ContinuationToken;
            cursor.ShouldNotBeNullOrEmpty();
        });

        var finalCounts = (await sut.GetEncryptionSummaryAsync(cancellationToken)).Value;
        finalCounts.ByKey["active"].ShouldBe(migrated + 5 + 1);
        (finalCounts.Plaintext + finalCounts.ByKey.Values.Sum()).ShouldBe(5L * count);
        var indexes = await verify();
        // An empty filtered recovery index may have no allocated pages on SQL Server.
        indexes.Values.Count(bytes => bytes > 0).ShouldBeGreaterThanOrEqualTo(2);
        indexes.Values.All(bytes => bytes >= 0).ShouldBeTrue();
        results.Count.ShouldBe(8);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "bITdevKit.slnx")))
        {
            root = root.Parent;
        }

        var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "artifacts", "secrets"));
        var report = new
        {
            Engine = engine, Names = count, Versions = 5 * count, Samples, PageSize, BatchSize, DeepOffset = count * 8 / 10,
            CountAllVersionsMilliseconds = countDuration, IndexBytes = indexes,
            Migration = new { MigratedVersions = migrated, TimedVersions = Samples * BatchSize, TimedMilliseconds = timedMigrationMilliseconds },
            Memory = "Process-wide managed allocations per sample", Workloads = results
        };
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, $"{engine}-{count}.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);

        async Task PageAsync(string after, int expected)
        {
            var page = (await sut.ListAsync(new("shipping-", PageSize, after), cancellationToken)).Value;
            page.Items.Count.ShouldBe(PageSize);
            page.Items[0].Name.ShouldBe(Name(expected, count));
            page.ContinuationToken.ShouldNotBeNullOrEmpty();
        }

        async Task MeasureAsync(string operation, Func<Task> run)
        {
            await run();
            var evidence = await inspect(operation, run);
            evidence.DatabaseCalls.ShouldBeGreaterThan(0);
            evidence.RowsExamined.ShouldBeInRange(operation == "miss" ? 0L : 1L, 200L);
            evidence.Plans.ShouldNotBeEmpty();
            evidence.CountingMethod.ShouldNotBeNullOrWhiteSpace();
            var samples = new double[Samples];
            var allocations = new long[Samples];
            for (var index = 0; index < Samples; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = GC.GetTotalAllocatedBytes(precise: true);
                timer.Restart();
                await run();
                samples[index] = timer.Elapsed.TotalMilliseconds;
                allocations[index] = GC.GetTotalAllocatedBytes(precise: true) - before;
            }

            Array.Sort(samples);
            Array.Sort(allocations);
            if (operation == "encryption-batch")
            {
                timedMigrationMilliseconds = samples.Sum();
            }

            var p95 = (int)Math.Ceiling(Samples * 0.95) - 1;
            samples[p95].ShouldBeGreaterThan(0);
            allocations[p95].ShouldBeGreaterThan(0);
            results.Add(new(operation, samples[p95], allocations[p95], evidence));
        }
    }

    private sealed record Measurement(string Operation, double P95Milliseconds, long P95AllocatedBytes, SecretScaleEvidence Evidence);
}
