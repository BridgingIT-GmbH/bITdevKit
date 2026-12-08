// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using System.Diagnostics;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Infrastructure.LiteDb;

/// <summary>Measures owner admission and native LiteDB lookup costs with independent disposable files.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityLiteDbOwnershipBenchmarks*'</code></example>
[MemoryDiagnoser]
public class ActiveEntityLiteDbOwnershipBenchmarks
{
    private const int Rows = 10_000;
    private readonly List<ActiveEntityBenchmarkStore> stores = [];
    private DirectoryInfo directDirectory;
    private global::LiteDB.LiteDatabase direct;
    private int keyOffset;

    /// <summary>Seeds one file per independent owner and a separate Direct-mode engine baseline.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        for (var index = 0; index < 4; index++)
        {
            this.stores.Add(await ActiveEntityBenchmarkStore.CreateAsync("LiteDB", Rows));
        }

        this.directDirectory = Directory.CreateTempSubdirectory("bdk-activeentity-direct-");
        var mapper = new global::LiteDB.BsonMapper();
        LiteDbActiveEntityMapping<MaintenanceTicketId>.Configure(mapper);
        mapper.Entity<MaintenanceTicket>().Ignore(ticket => ticket.DomainEvents);
        this.direct = new global::LiteDB.LiteDatabase(Path.Combine(this.directDirectory.FullName, "direct.db"), mapper);
        this.direct.GetCollection<MaintenanceTicket>(ActiveEntityBenchmarkStore.TicketCollection)
            .InsertBulk(Enumerable.Range(0, Rows).Select(ActiveEntityBenchmarkStore.Row), 1000);
    }

    /// <summary>Executes one native lookup outside the owner executor on the separate file.</summary>
    /// <example><code>var count = benchmark.DirectEngine();</code></example>
    [Benchmark]
    public int DirectEngine() => this.direct.GetCollection<MaintenanceTicket>(ActiveEntityBenchmarkStore.TicketCollection)
        .FindById(this.NextKey().Value) is null ? 0 : 1;

    /// <summary>Executes one lookup on a scoped native owner session.</summary>
    /// <example><code>var count = await benchmark.OneScopeAsync();</code></example>
    [Benchmark]
    public Task<int> OneScopeAsync() => LookupAsync(this.stores[0], this.NextKey());

    /// <summary>Measures four concurrent requests serialized through one owner.</summary>
    /// <example><code>var count = await benchmark.SharedOwnerAsync();</code></example>
    [Benchmark(OperationsPerInvoke = 4)]
    public async Task<int> SharedOwnerAsync() =>
        (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => LookupAsync(this.stores[0], this.NextKey())))).Sum();

    /// <summary>Measures four concurrent requests on different owned files.</summary>
    /// <example><code>var count = await benchmark.IndependentOwnersAsync();</code></example>
    [Benchmark(OperationsPerInvoke = 4)]
    public async Task<int> IndependentOwnersAsync() =>
        (await Task.WhenAll(this.stores.Select(store => LookupAsync(store, this.NextKey())))).Sum();

    /// <summary>Measures the interval between a scope's native request and the start of its command.</summary>
    /// <remarks>The interval includes owner admission and native executor dispatch. Each successful request uses one indexed lookup.</remarks>
    /// <example><code>await ActiveEntityLiteDbOwnershipBenchmarks.MeasureAdmissionAsync();</code></example>
    public static async Task MeasureAdmissionAsync()
    {
        var fixture = new ActiveEntityLiteDbOwnershipBenchmarks();
        try
        {
            await fixture.SetupAsync();
            Console.WriteLine("scenario,requests,native_calls,median_admission_us,p95_admission_us,requests_per_second");
            await fixture.MeasureAsync("one_scope", [fixture.stores[0]]);
            await fixture.MeasureAsync("shared_owner", Enumerable.Repeat(fixture.stores[0], 4).ToArray());
            await fixture.MeasureAsync("independent_owners", fixture.stores.ToArray());
        }
        finally
        {
            await fixture.CleanupAsync();
        }
    }

    /// <summary>Releases all database owners and removes their disposable files.</summary>
    /// <example><code>await benchmark.CleanupAsync();</code></example>
    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        this.direct?.Dispose();
        this.directDirectory?.Delete(recursive: true);
        foreach (var store in this.stores)
        {
            await store.DisposeAsync();
        }
    }

    private MaintenanceTicketId NextKey() => ActiveEntityBenchmarkStore.Key(this.keyOffset++ % Rows);

    private async Task MeasureAsync(string scenario, ActiveEntityBenchmarkStore[] owners)
    {
        const int WarmupBatches = 24;
        const int MeasurementBatches = 256;
        var samples = new List<double>(MeasurementBatches * owners.Length);
        for (var batch = 0; batch < WarmupBatches; batch++)
        {
            await Task.WhenAll(owners.Select(owner => MeasureLookupAsync(owner, this.NextKey())));
        }

        var started = Stopwatch.GetTimestamp();
        for (var batch = 0; batch < MeasurementBatches; batch++)
        {
            samples.AddRange(await Task.WhenAll(owners.Select(owner => MeasureLookupAsync(owner, this.NextKey()))));
        }

        var throughput = samples.Count / Stopwatch.GetElapsedTime(started).TotalSeconds;
        samples.Sort();
        var median = (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
        var p95 = samples[(int)Math.Ceiling(samples.Count * 0.95) - 1];
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{scenario},{samples.Count},{samples.Count},{median:F2},{p95:F2},{throughput:F0}"));
    }

    private static async Task<double> MeasureLookupAsync(ActiveEntityBenchmarkStore store, MaintenanceTicketId key)
    {
        await using var scope = store.Open();
        var requested = Stopwatch.GetTimestamp();
        return await scope.NativeLiteDbAsync(database =>
        {
            var elapsed = Stopwatch.GetElapsedTime(requested).TotalMicroseconds;
            var result = database.GetCollection<MaintenanceTicket>(ActiveEntityBenchmarkStore.TicketCollection).FindById(key.Value);
            return result is null ? throw new InvalidOperationException("The owner lookup lost a seeded row.") : elapsed;
        });
    }

    private static async Task<int> LookupAsync(ActiveEntityBenchmarkStore store, MaintenanceTicketId key)
    {
        await using var scope = store.Open();
        return await scope.NativeLiteDbAsync(database => database.GetCollection<MaintenanceTicket>(ActiveEntityBenchmarkStore.TicketCollection)
            .FindById(key.Value) is null ? 0 : 1);
    }
}
