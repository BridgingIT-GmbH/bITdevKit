// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Compares three SQL Server insert paths with the same typed IDs and one commit per measured batch.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityBulkInsertBenchmarks*' --job Dry --inProcess</code></example>
[MemoryDiagnoser]
public class ActiveEntityBulkInsertBenchmarks
{
    private ActiveEntityBenchmarkStore store;
    private ServiceProvider services;
    private MaintenanceTicket[] tickets;

    /// <summary>Gets or sets the logical batch size.</summary>
    /// <example><code>benchmark.Rows = 1000;</code></example>
    [Params(1_000, 10_000)]
    public int Rows { get; set; }

    /// <summary>Creates a disposable SQL Server schema and registers both bulk entry points.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        this.store = await ActiveEntityBenchmarkStore.CreateAsync("SQL Server", 0);
        await using var lease = this.store.Open();
        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddSqlServerDbContext<MaintenanceDbContext>(lease.Database.Database.GetConnectionString());
        registrations.AddEntityFrameworkBulkInserter<MaintenanceTicket, MaintenanceDbContext>();
        registrations.AddActiveEntity(c => c.For<MaintenanceTicket, MaintenanceTicketId>().UseEntityFrameworkProvider<MaintenanceDbContext>());
        this.services = registrations.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Creates equivalent detached rows outside the timed iteration.</summary>
    /// <example><code>benchmark.PrepareRows();</code></example>
    [IterationSetup]
    public void PrepareRows() => this.tickets = Enumerable.Range(0, this.Rows).Select(ActiveEntityBenchmarkStore.Row).ToArray();

    /// <summary>Measures the existing injected native bulk API.</summary>
    /// <example><code>var rows = await benchmark.InjectedBulkAsync();</code></example>
    [Benchmark(Baseline = true)]
    public async Task<long> InjectedBulkAsync()
    {
        await using var scope = this.services.CreateAsyncScope();
        return Required(await scope.ServiceProvider.GetRequiredService<IEntityBulkInserter<MaintenanceTicket>>().InsertAsync(this.tickets));
    }

    /// <summary>Measures native insertion through the selected ActiveEntity context.</summary>
    /// <example><code>var rows = await benchmark.ActiveEntityBulkAsync();</code></example>
    [Benchmark]
    public async Task<long> ActiveEntityBulkAsync()
    {
        await using var scope = this.services.CreateAsyncScope();
        return Required(await MaintenanceTicket.BulkInsertAsync(GetContext(scope.ServiceProvider), this.tickets));
    }

    /// <summary>Measures ordinary ActiveEntity inserts under one caller-owned transaction.</summary>
    /// <example><code>var rows = await benchmark.ActiveEntityBatchAsync();</code></example>
    [Benchmark]
    public async Task<long> ActiveEntityBatchAsync()
    {
        await using var scope = this.services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MaintenanceDbContext>();
        var result = await MaintenanceTicket.WithTransactionAsync<long>(GetContext(scope.ServiceProvider), async c =>
        {
            long inserted = 0;
            foreach (var chunk in this.tickets.Chunk(100))
            {
                foreach (var item in await MaintenanceTicket.InsertAsync(c, chunk))
                {
                    if (item.IsFailure)
                    {
                        return Result<long>.Failure(item);
                    }

                    inserted++;
                }

                db.ChangeTracker.Clear();
            }

            return Result<long>.Success(inserted);
        });
        return Required(result);
    }

    /// <summary>Verifies committed IDs in an independent context before resetting the table.</summary>
    /// <example><code>benchmark.VerifyAndReset();</code></example>
    [IterationCleanup]
    public void VerifyAndReset() => this.VerifyAndResetAsync().GetAwaiter().GetResult();

    private async Task VerifyAndResetAsync()
    {
        await using var lease = this.store.Open();
        var table = lease.Database.Set<MaintenanceTicket>();
        var ids = await table.Select(t => t.Id).ToArrayAsync();
        if (ids.Length != this.Rows || !ids.ToHashSet().SetEquals(this.tickets.Select(t => t.Id)))
        {
            throw new InvalidOperationException("The bulk benchmark did not persist the expected typed IDs.");
        }

        await table.ExecuteDeleteAsync();
    }

    /// <summary>Disposes the service provider and disposable SQL Server instance.</summary>
    /// <example><code>await benchmark.DisposeAsync();</code></example>
    [GlobalCleanup]
    public async Task DisposeAsync()
    {
        if (this.services is not null)
        {
            await this.services.DisposeAsync();
        }

        if (this.store is not null)
        {
            await this.store.DisposeAsync();
        }
    }

    private static ActiveEntityContext<MaintenanceTicket, MaintenanceTicketId> GetContext(IServiceProvider services) =>
        new(services.GetRequiredService<IActiveEntityEntityProvider<MaintenanceTicket, MaintenanceTicketId>>(), []);

    private static long Required(Result<long> result) =>
        result.IsSuccess ? result.Value : throw new InvalidOperationException(result.ToString());
}
