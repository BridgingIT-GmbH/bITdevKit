// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Compares a generated named query with an equivalent generic repository page.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityRepositoryBenchmarks*'</code></example>
[MemoryDiagnoser]
public class ActiveEntityRepositoryBenchmarks
{
    private ActiveEntityBenchmarkStore store;

    /// <summary>Gets or sets the relational backend.</summary>
    /// <example><code>benchmark.Engine = "SQLite";</code></example>
    [ParamsSource(nameof(Engines))]
    public string Engine { get; set; }

    /// <summary>Gets the relational backends for the matched repository workload.</summary>
    /// <example><code>var engines = benchmark.Engines;</code></example>
    public IEnumerable<string> Engines => ActiveEntityBenchmarkStore.Engines.Where(engine => engine != "LiteDB");

    /// <summary>Seeds 10,000 tickets and verifies the two selections before timing.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        this.store = await ActiveEntityBenchmarkStore.CreateAsync(this.Engine, 10_000, ActiveEntityBenchmarkStore.RowWithDistinctSubject);
        var repository = await this.RepositoryAsync();
        var generated = await this.GeneratedAsync();
        if (repository.Total != generated.Total || !repository.Items.SequenceEqual(generated.Items))
        {
            throw new InvalidOperationException("The generated and repository pages disagree.");
        }
    }

    /// <summary>Reads the page and the unpaged count through the generic repository.</summary>
    /// <example><code>var page = await benchmark.RepositoryAsync();</code></example>
    [Benchmark(Baseline = true)]
    public async Task<(long Total, IEnumerable<string> Items)> RepositoryAsync()
    {
        await using var lease = this.store.Open();
        IGenericRepository<MaintenanceTicket> repository =
            new EntityFrameworkGenericRepository<MaintenanceTicket>(NullLoggerFactory.Instance, lease.Database);
        var spec = new Specification<MaintenanceTicket>(ticket => ticket.Status == 0 && ticket.OpenedAt < ActiveEntityBenchmarkStore.Cutoff);
        var total = await repository.CountAsync(spec);
        var page = await repository.ProjectAllAsync(spec, ticket => ticket.Subject,
            new FindOptions<MaintenanceTicket>(take: 25, orderExpression: ticket => ticket.Id) { NoTracking = true });
        return (total, page);
    }

    /// <summary>Reads the same page and metadata with the generated query.</summary>
    /// <example><code>var page = await benchmark.GeneratedAsync();</code></example>
    [Benchmark]
    public async Task<(long Total, IEnumerable<string> Items)> GeneratedAsync()
    {
        await using var lease = this.store.Open();
        var context = lease.Context<MaintenanceTicket, MaintenanceTicketId>();
        var result = await MaintenanceTicket.Query(context).Open().OpenedBefore(ActiveEntityBenchmarkStore.Cutoff)
            .OrderBy(ticket => ticket.Id).Take(25).ProjectAllPagedAsync(ticket => ticket.Subject);
        return result.IsSuccess ? (result.TotalCount, result.Value) : throw new InvalidOperationException(result.ToString());
    }

    /// <summary>Disposes the backend after a benchmark case.</summary>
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
