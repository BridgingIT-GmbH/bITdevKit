// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.LiteDb;

/// <summary>Compares LiteDB's bounded compound-order and distinct pages with equivalent owner-session reads.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityLiteDbFallbackBenchmarks*'</code></example>
[MemoryDiagnoser]
public class ActiveEntityLiteDbFallbackBenchmarks
{
    private const int Rows = 10_000;
    private const int Skip = 200;
    private const int Take = 25;
    private static readonly Specification<MaintenanceTicket> Open = new(t => t.Status == 0);
    private ActiveEntityBenchmarkStore store;

    /// <summary>Gets or sets whether to select one ticket per timestamp or break timestamp ties by identifier.</summary>
    /// <example><code>benchmark.Distinct = true;</code></example>
    [Params(false, true)]
    public bool Distinct { get; set; }

    /// <summary>Seeds tied timestamps and verifies both the selected representatives and the page order.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        this.store = await ActiveEntityBenchmarkStore.CreateAsync("LiteDB", Rows, index =>
        {
            var ticket = ActiveEntityBenchmarkStore.RowWithDistinctSubject(index);
            ticket.OpenedAt = ActiveEntityBenchmarkStore.Cutoff.AddDays(-1).AddSeconds(index / 8);
            return ticket;
        });
        var native = await this.NativeAsync();
        Verify(await this.ActiveEntityAsync());
        Verify(await this.ProviderAsync());

        void Verify((long Total, IEnumerable<MaintenanceTicket> Items) actual)
        {
            static (MaintenanceTicketId, DateTime, string) Values(MaintenanceTicket t) => (t.Id, t.OpenedAt, t.Subject);
            var expectedTotal = this.Distinct ? Rows / 8 : Rows / 4;
            if (native.Total != expectedTotal || actual.Total != native.Total || native.Items.Count() != Take
                || !actual.Items.Select(Values).SequenceEqual(native.Items.Select(Values)))
            {
                throw new InvalidOperationException("The LiteDB fallback page disagrees with the matched native read.");
            }
        }
    }

    /// <summary>Times a native indexed selection followed by equivalent client ordering and paging.</summary>
    /// <example><code>var page = await benchmark.NativeAsync();</code></example>
    [Benchmark(Baseline = true)]
    public async Task<(long Total, IEnumerable<MaintenanceTicket> Items)> NativeAsync()
    {
        await using var lease = this.store.Open();
        return await lease.NativeLiteDbAsync<(long, IEnumerable<MaintenanceTicket>)>(db =>
        {
            var collection = db.GetCollection<MaintenanceTicket>(ActiveEntityBenchmarkStore.TicketCollection);
            var tickets = collection.Query().Where(t => t.Status == 0).ToList();
            if (this.Distinct)
            {
                var unique = tickets.DistinctBy(t => t.OpenedAt).ToArray();
                return (unique.Length, unique.OrderBy(t => t.OpenedAt).Skip(Skip).Take(Take).ToArray());
            }

            return (tickets.Count, tickets.OrderBy(t => t.OpenedAt).ThenBy(t => t.Id.Value).Skip(Skip).Take(Take).ToArray());
        });
    }

    /// <summary>Times the public ActiveEntity page.</summary>
    /// <example><code>var page = await benchmark.ActiveEntityAsync();</code></example>
    [Benchmark]
    public Task<(long Total, IEnumerable<MaintenanceTicket> Items)> ActiveEntityAsync() => this.ReadAsync(publicApi: true);

    /// <summary>Times the provider page on the same scoped owner.</summary>
    /// <example><code>var page = await benchmark.ProviderAsync();</code></example>
    [Benchmark]
    public Task<(long Total, IEnumerable<MaintenanceTicket> Items)> ProviderAsync() => this.ReadAsync(publicApi: false);

    private async Task<(long Total, IEnumerable<MaintenanceTicket> Items)> ReadAsync(bool publicApi)
    {
        await using var lease = this.store.Open();
        var context = lease.Context<MaintenanceTicket, MaintenanceTicketId>();
        var options = new FindOptions<MaintenanceTicket>(skip: Skip, take: Take, orderExpression: t => t.OpenedAt);
        if (this.Distinct)
        {
            options.Distinct = new(t => t.OpenedAt);
        }
        else
        {
            options.AddOrder(new(t => t.Id));
        }

        var page = publicApi ? await MaintenanceTicket.FindAllPagedAsync(context, Open, options)
            : await context.Provider.FindAllPagedAsync(Open, options);
        return page.IsSuccess ? (page.TotalCount, page.Value) : throw new InvalidOperationException(page.ToString());
    }

    /// <summary>Releases the owner and its disposable LiteDB file.</summary>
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

/// <summary>Compares native Int32 allocation with direct provider and public typed-ID inserts.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityLiteDbNumericKeyBenchmarks*'</code></example>
[MemoryDiagnoser]
public class ActiveEntityLiteDbNumericKeyBenchmarks
{
    private const int Rows = 10_000;
    private const string Collection = "numeric_tickets";
    private const string Subject = "Inspect the fan";
    private ActiveEntityBenchmarkStore store;
    private int key;

    /// <summary>Seeds 10,000 assigned keys in a collection that allocates subsequent keys natively.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        this.store = await ActiveEntityBenchmarkStore.CreateAsync("LiteDB", 0,
            configureLiteDb: c => c.For<NumericTicket, NumericTicketId>().UseLiteDbProvider(o => o.CollectionName = Collection));
        await using var lease = this.store.Open();
        await lease.NativeLiteDbAsync(db => db.GetCollection<NumericTicket>(Collection, global::LiteDB.BsonAutoId.Int32)
            .InsertBulk(Enumerable.Range(1, Rows).Select(id => new NumericTicket { Id = NumericTicketId.Create(id), Subject = Subject }), 1000),
            write: true);
    }

    /// <summary>Inserts via the owner session and returns the key allocated by LiteDB.</summary>
    /// <example><code>var key = await benchmark.NativeAsync();</code></example>
    [Benchmark(Baseline = true)]
    public async Task<int> NativeAsync()
    {
        await using var lease = this.store.Open();
        return this.key = await lease.NativeLiteDbAsync(db =>
            db.GetCollection<global::LiteDB.BsonDocument>(Collection, global::LiteDB.BsonAutoId.Int32)
                .Insert(new global::LiteDB.BsonDocument { [nameof(NumericTicket.Subject)] = Subject }).AsInt32, write: true);
    }

    /// <summary>Inserts via the public model API and returns the allocated key as an Int32.</summary>
    /// <example><code>var key = await benchmark.ActiveEntityAsync();</code></example>
    [Benchmark]
    public Task<int> ActiveEntityAsync() => this.InsertAsync(publicApi: true);

    /// <summary>Inserts via the provider directly and returns the allocated key as an Int32.</summary>
    /// <example><code>var key = await benchmark.ProviderAsync();</code></example>
    [Benchmark]
    public Task<int> ProviderAsync() => this.InsertAsync(publicApi: false);

    private async Task<int> InsertAsync(bool publicApi)
    {
        await using var lease = this.store.Open();
        var context = lease.Context<NumericTicket, NumericTicketId>();
        var ticket = new NumericTicket { Subject = Subject };
        var result = publicApi ? await ticket.InsertAsync(context) : await context.Provider.InsertAsync(ticket);
        return this.key = result.IsSuccess ? result.Value.Id.Value : throw new InvalidOperationException(result.ToString());
    }

    /// <summary>Verifies the returned key against stored BSON and removes the inserted row.</summary>
    /// <example><code>benchmark.VerifyAndReset();</code></example>
    [IterationCleanup]
    public void VerifyAndReset() => this.VerifyAndResetAsync().GetAwaiter().GetResult();

    private async Task VerifyAndResetAsync()
    {
        await using var lease = this.store.Open();
        await lease.NativeLiteDbAsync(db =>
        {
            var collection = db.GetCollection<global::LiteDB.BsonDocument>(Collection);
            var stored = collection.FindById(this.key);
            if (this.key <= Rows || stored is null || !stored["_id"].IsInt32 || stored["_id"].AsInt32 != this.key
                || stored[nameof(NumericTicket.Subject)].AsString != Subject || !collection.Delete(this.key))
            {
                throw new InvalidOperationException("The allocated numeric key did not match the stored ticket.");
            }

            return true;
        }, write: true);
    }

    /// <summary>Releases the owner and its disposable LiteDB file.</summary>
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

/// <summary>Models a LiteDB ticket with a source-generated numeric identifier.</summary>
/// <example><code>var ticket = new NumericTicket { Subject = "Inspect the fan" };</code></example>
[TypedEntityId<int>]
public partial class NumericTicket : ActiveEntity<NumericTicket, NumericTicketId>
{
    /// <summary>Gets or sets the ticket description.</summary>
    /// <example><code>ticket.Subject = "Inspect the fan";</code></example>
    public string Subject { get; set; }
}
