// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.EntityFrameworkCore;

/// <summary>Compares generated queries, direct providers, and native reads on identical selections.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityReadBenchmarks*' --job Dry</code></example>
[MemoryDiagnoser]
public class ActiveEntityReadBenchmarks
{
    private static readonly string[] ReadOperations =
        ["Hit", "Miss", "Exists", "Count", "EntityPage", "ProjectionPage", "DeepEntityPage", "DeepProjectionPage"];
    private ActiveEntityBenchmarkStore store;
    private ActiveEntityBenchmarkLease reused;
    private readonly ActiveEntityBenchmarkLogging logging = new();
    private int keyOffset;

    /// <summary>Gets or sets the persistent backend for all three baselines.</summary>
    /// <example><code>benchmark.Engine = "SQLite";</code></example>
    [ParamsSource(nameof(Engines))]
    public string Engine { get; set; }

    /// <summary>Gets or sets the number of seeded rows.</summary>
    /// <example><code>benchmark.Rows = 10_000;</code></example>
    [ParamsSource(nameof(RowCounts))]
    public int Rows { get; set; }

    /// <summary>Gets or sets the matched read workload.</summary>
    /// <example><code>benchmark.Operation = "ProjectionPage";</code></example>
    [ParamsSource(nameof(Operations))]
    public string Operation { get; set; }

    /// <summary>Gets or sets whether to reuse the context or session between invocations.</summary>
    /// <example><code>benchmark.ReuseScope = true;</code></example>
    [ParamsSource(nameof(ScopeModes))]
    public bool ReuseScope { get; set; }

    /// <summary>Gets the persistent backends configured for this run.</summary>
    /// <example><code>var engines = benchmark.Engines;</code></example>
    public IEnumerable<string> Engines => ActiveEntityBenchmarkStore.Engines;

    /// <summary>Gets the main and scaling fixture sizes.</summary>
    /// <example><code>var sizes = benchmark.RowCounts;</code></example>
    public IEnumerable<int> RowCounts => Environment.GetEnvironmentVariable("BDK_ACTIVEENTITY_ROWS") switch
    {
        "10000" => [10_000],
        "100000" => [100_000],
        null or "" => ActiveEntityBenchmarkStore.Smoke ? [10_000] : [10_000, 100_000],
        _ => throw new InvalidOperationException("Set BDK_ACTIVEENTITY_ROWS to 10000 or 100000.")
    };

    /// <summary>Gets the read workloads selected for this run.</summary>
    /// <example><code>var cases = benchmark.Operations;</code></example>
    public IEnumerable<string> Operations => Environment.GetEnvironmentVariable("BDK_ACTIVEENTITY_READ") switch
    {
        null or "" => ActiveEntityBenchmarkStore.Smoke ? ["Hit", "ProjectionPage"] : ReadOperations,
        var operation when ReadOperations.Contains(operation) => [operation],
        _ => throw new InvalidOperationException("Set BDK_ACTIVEENTITY_READ to a supported read operation.")
    };

    /// <summary>Gets the scope modes selected for this run.</summary>
    /// <example><code>var modes = benchmark.ScopeModes;</code></example>
    public IEnumerable<bool> ScopeModes => ActiveEntityBenchmarkStore.Smoke ? [true] : [false, true];

    /// <summary>Seeds the database and verifies equivalent results before measurement.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        this.store = await ActiveEntityBenchmarkStore.CreateAsync(this.Engine, this.Rows, ActiveEntityBenchmarkStore.RowWithDistinctSubject);
        this.reused = this.ReuseScope ? this.store.Open() : null;
        var native = await this.NativeAsync();
        var expectedTotal = this.Operation switch
        {
            "Hit" or "Exists" => 1,
            "Miss" => 0,
            _ => this.Rows / 4
        };
        if (native.Total != expectedTotal || (this.Operation.EndsWith("Page", StringComparison.Ordinal)
            && (native.Subjects?.Count() ?? native.Tickets?.Count()) != 25))
        {
            throw new InvalidOperationException("The read benchmark fixture did not produce the expected selection.");
        }

        this.keyOffset = 0;
        Verify(native, await this.ActiveEntityAsync());
        this.keyOffset = 0;
        Verify(native, await this.ProviderAsync());
        this.keyOffset = 0;
        Verify(native, await this.WithLoggingAsync());
        if (this.logging.Count != 1)
        {
            throw new InvalidOperationException("Expected one ActiveEntity operation log.");
        }

        this.keyOffset = 0;
    }

    /// <summary>Times the native EF Core or LiteDB owner-session read.</summary>
    /// <example><code>var count = await benchmark.NativeAsync();</code></example>
    [Benchmark(Baseline = true)]
    public async Task<ReadResult> NativeAsync()
    {
        await using var opened = this.ReuseScope ? null : this.store.Open();
        var lease = this.reused ?? opened;
        var key = this.NextKey();
        var skip = this.Offset();
        if (lease.Database is { } database)
        {
            var tickets = database.Set<MaintenanceTicket>().AsNoTracking();
            if (this.Operation is "Hit" or "Miss")
            {
                return Found(await tickets.SingleOrDefaultAsync(ticket => ticket.Id == key));
            }

            if (this.Operation == "Exists")
            {
                return new(await tickets.AnyAsync(ticket => ticket.Id == key) ? 1 : 0);
            }

            var selection = tickets.Where(ticket => ticket.Status == 0 && ticket.OpenedAt < ActiveEntityBenchmarkStore.Cutoff);
            var total = await selection.LongCountAsync();
            return this.Operation == "Count" ? new(total) : this.IsProjection
                ? new(total, Subjects: await selection.OrderBy(ticket => ticket.Id).Skip(skip).Take(25).Select(ticket => ticket.Subject).ToListAsync())
                : new(total, Tickets: await selection.OrderBy(ticket => ticket.Id).Skip(skip).Take(25).ToListAsync());
        }

        return await lease.NativeLiteDbAsync(database =>
        {
            var collection = database.GetCollection<MaintenanceTicket>(ActiveEntityBenchmarkStore.TicketCollection);
            if (this.Operation == "Exists")
            {
                return database.GetCollection<global::LiteDB.BsonDocument>(ActiveEntityBenchmarkStore.TicketCollection)
                    .FindById(key.Value) is null ? new ReadResult(0) : new ReadResult(1);
            }

            if (this.Operation is "Hit" or "Miss")
            {
                return Found(collection.FindById(key.Value));
            }

            var query = collection.Query().Where(ticket => ticket.Status == 0 && ticket.OpenedAt < ActiveEntityBenchmarkStore.Cutoff);
            var total = query.LongCount();
            if (this.Operation == "Count")
            {
                return new ReadResult(total);
            }

            query = collection.Query().Where(ticket => ticket.Status == 0 && ticket.OpenedAt < ActiveEntityBenchmarkStore.Cutoff)
                .OrderBy(ticket => ticket.Id);
            return this.IsProjection
                ? new ReadResult(total, Subjects: query.Select(global::LiteDB.BsonExpression.Create("{ Subject: $.Subject }"))
                    .Skip(skip).Limit(25).ToList().Select(row => row["Subject"].AsString).ToArray())
                : new ReadResult(total, Tickets: query.Skip(skip).Limit(25).ToList());
        });
    }

    /// <summary>Times public ActiveEntity reads and the generated named query path.</summary>
    /// <example><code>var count = await benchmark.ActiveEntityAsync();</code></example>
    [Benchmark]
    public Task<ReadResult> ActiveEntityAsync() => this.ReadActiveEntityAsync();

    /// <summary>Times the same public read with structured operation logging enabled.</summary>
    /// <example><code>var result = await benchmark.WithLoggingAsync();</code></example>
    [Benchmark]
    public Task<ReadResult> WithLoggingAsync() => this.ReadActiveEntityAsync(this.logging.Behavior);

    private async Task<ReadResult> ReadActiveEntityAsync(params IActiveEntityBehavior<MaintenanceTicket>[] behaviors)
    {
        await using var opened = this.ReuseScope ? null : this.store.Open();
        var context = (this.reused ?? opened).Context<MaintenanceTicket, MaintenanceTicketId>(behaviors);
        var key = this.NextKey();
        if (this.Operation is "Hit" or "Miss")
        {
            return Found(await MaintenanceTicket.FindOneAsync(context, key, new FindOptions<MaintenanceTicket> { NoTracking = true }));
        }

        if (this.Operation == "Exists")
        {
            return new(Required(await MaintenanceTicket.ExistsAsync(context, key)) ? 1 : 0);
        }

        var query = MaintenanceTicket.Query(context).Open().OpenedBefore(ActiveEntityBenchmarkStore.Cutoff);
        return this.Operation switch
        {
            "Count" => new(Required(await query.CountAsync())),
            _ when this.IsProjection => Projected(await query.OrderBy(ticket => ticket.Id).Skip(this.Offset()).Take(25)
                .ProjectAllPagedAsync(ticket => ticket.Subject)),
            _ => Page(await MaintenanceTicket.FindAllPagedAsync(context, Selection(), Options(this.Offset())))
        };
    }

    /// <summary>Times the equivalent direct provider call.</summary>
    /// <example><code>var count = await benchmark.ProviderAsync();</code></example>
    [Benchmark]
    public async Task<ReadResult> ProviderAsync()
    {
        await using var opened = this.ReuseScope ? null : this.store.Open();
        var provider = (this.reused ?? opened).Context<MaintenanceTicket, MaintenanceTicketId>().Provider;
        var key = this.NextKey();
        if (this.Operation is "Hit" or "Miss")
        {
            return Found(await provider.FindOneAsync(key, new FindOptions<MaintenanceTicket> { NoTracking = true }));
        }

        if (this.Operation == "Exists")
        {
            return new(Required(await provider.ExistsAsync(key)) ? 1 : 0);
        }

        var filter = Selection();
        if (this.Operation == "Count")
        {
            return new(Required(await provider.CountAsync(filter)));
        }

        var options = Options(this.Offset());
        return this.IsProjection
            ? Projected(await provider.ProjectAllPagedAsync(filter, ticket => ticket.Subject, options))
            : Page(await provider.FindAllPagedAsync(filter, options));
    }

    /// <summary>Releases the reused context and deletes disposable benchmark data.</summary>
    /// <example><code>await benchmark.CleanupAsync();</code></example>
    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        if (this.reused is not null)
        {
            await this.reused.DisposeAsync();
        }

        if (this.store is not null)
        {
            await this.store.DisposeAsync();
        }
    }

    private bool IsProjection => this.Operation.EndsWith("ProjectionPage", StringComparison.Ordinal);

    private int Offset() => this.Operation.StartsWith("Deep", StringComparison.Ordinal) ? this.Rows / 5 : 0;

    private MaintenanceTicketId NextKey() => this.Operation == "Miss"
        ? ActiveEntityBenchmarkStore.Key(this.Rows + (this.keyOffset++ & 255))
        : ActiveEntityBenchmarkStore.Key(this.keyOffset++ % this.Rows);

    private static Specification<MaintenanceTicket> Selection() =>
        new(ticket => ticket.Status == 0 && ticket.OpenedAt < ActiveEntityBenchmarkStore.Cutoff);

    private static FindOptions<MaintenanceTicket> Options(int offset) =>
        new(skip: offset, take: 25, orderExpression: ticket => ticket.Id) { NoTracking = true };

    private static T Required<T>(BridgingIT.DevKit.Common.Result<T> result) =>
        result.IsSuccess ? result.Value : throw new InvalidOperationException(result.ToString());

    private static ReadResult Found(BridgingIT.DevKit.Common.Result<MaintenanceTicket> result) =>
        result.IsSuccess ? Found(result.Value) : result.HasError<BridgingIT.DevKit.Common.NotFoundError>()
            ? new(0) : throw new InvalidOperationException(result.ToString());

    private static ReadResult Found(MaintenanceTicket ticket) =>
        ticket is null ? new(0) : new(1, Tickets: new[] { ticket });

    private static ReadResult Projected(BridgingIT.DevKit.Common.ResultPaged<string> page) =>
        page.IsSuccess ? new(page.TotalCount, Subjects: page.Value) : throw new InvalidOperationException(page.ToString());

    private static ReadResult Page(BridgingIT.DevKit.Common.ResultPaged<MaintenanceTicket> page) =>
        page.IsSuccess ? new(page.TotalCount, Tickets: page.Value) : throw new InvalidOperationException(page.ToString());

    private static void Verify(ReadResult expected, ReadResult actual)
    {
        static (MaintenanceTicketId, string, int, DateTime, Guid) Values(MaintenanceTicket ticket) =>
            (ticket.Id, ticket.Subject, ticket.Status, ticket.OpenedAt, ticket.ConcurrencyVersion);

        if (expected.Total != actual.Total
            || !(expected.Subjects ?? []).SequenceEqual(actual.Subjects ?? [])
            || !(expected.Tickets ?? []).Select(Values).SequenceEqual((actual.Tickets ?? []).Select(Values)))
        {
            throw new InvalidOperationException("The read benchmark paths returned different results.");
        }
    }

    /// <summary>Carries the count, matched entity, or ordered page for verification outside measurement.</summary>
    /// <param name="Total">The number of matching rows before paging.</param>
    /// <param name="Tickets">The matched ticket or paged ticket entities.</param>
    /// <param name="Subjects">The ordered subjects when projecting a page.</param>
    /// <example><code>var total = (await benchmark.NativeAsync()).Total;</code></example>
    public readonly record struct ReadResult(long Total, IEnumerable<MaintenanceTicket> Tickets = null, IEnumerable<string> Subjects = null);
}
