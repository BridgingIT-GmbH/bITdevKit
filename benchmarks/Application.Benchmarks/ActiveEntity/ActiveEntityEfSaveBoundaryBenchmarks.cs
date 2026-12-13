// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;

/// <summary>Measures the effect of deferring saves when a caller owns a relational transaction.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityEfSaveBoundaryBenchmarks*'</code></example>
[MemoryDiagnoser]
public class ActiveEntityEfSaveBoundaryBenchmarks
{
    private ActiveEntityBenchmarkStore store;

    /// <summary>Gets or sets the relational backend.</summary>
    /// <example><code>benchmark.Engine = "SQLite";</code></example>
    [ParamsSource(nameof(Engines))]
    public string Engine { get; set; }

    /// <summary>Gets the relational engines for the save-boundary comparison.</summary>
    /// <example><code>var engines = benchmark.Engines;</code></example>
    public IEnumerable<string> Engines => ActiveEntityBenchmarkStore.Engines.Where(engine => engine != "LiteDB");

    /// <summary>Seeds the relational fixture before timing.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync() => this.store = await ActiveEntityBenchmarkStore.CreateAsync(this.Engine, 10_000);

    /// <summary>Persists ten writes with a save per write in one transaction.</summary>
    /// <example><code>await benchmark.SavePerWriteAsync();</code></example>
    [Benchmark(Baseline = true)]
    public Task SavePerWriteAsync() => this.WriteAsync(savePerWrite: true);

    /// <summary>Persists the same ten writes with one final save in one transaction.</summary>
    /// <example><code>await benchmark.DeferSaveAsync();</code></example>
    [Benchmark]
    public Task DeferSaveAsync() => this.WriteAsync(savePerWrite: false);

    private async Task WriteAsync(bool savePerWrite)
    {
        await using var lease = this.store.Open();
        var context = lease.Database;
        await using var transaction = await context.Database.BeginTransactionAsync();
        for (var index = 0; index < 10; index++)
        {
            context.Add(new MaintenanceTicket
            {
                Status = 9,
                Subject = "Inspect maintenance equipment",
                OpenedAt = ActiveEntityBenchmarkStore.Cutoff,
                ConcurrencyVersion = Guid.NewGuid()
            });
            if (savePerWrite)
            {
                await context.SaveChangesAsync();
            }
        }

        if (!savePerWrite)
        {
            await context.SaveChangesAsync();
        }

        await transaction.CommitAsync();
    }

    /// <summary>Verifies and removes committed fixture rows between measurements.</summary>
    /// <example><code>benchmark.Reset();</code></example>
    [IterationCleanup]
    public void Reset() => this.ResetAsync().GetAwaiter().GetResult();

    private async Task ResetAsync()
    {
        await using var lease = this.store.Open();
        if (await lease.Database.Set<MaintenanceTicket>().Where(ticket => ticket.Status == 9).ExecuteDeleteAsync() != 10)
        {
            throw new InvalidOperationException("The transaction should commit ten benchmark rows.");
        }
    }

    /// <summary>Disposes the backend after timing.</summary>
    /// <example><code>await benchmark.CleanupAsync();</code></example>
    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        if (this.store is not null)
        {
            await this.store.DisposeAsync();
        }
    }
}
