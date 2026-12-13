// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.EntityFrameworkCore;

/// <summary>Compares durable ActiveEntity and native writes with reset work outside measurement.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityWriteBenchmarks*'</code></example>
[MemoryDiagnoser]
public class ActiveEntityWriteBenchmarks
{
    private const int Rows = 10_000;
    private const int InsertedStatus = 9;
    private const string UpdatedSubject = "Updated during benchmark";
    private static readonly string[] WriteOperations =
        ["Insert", "TrackedUpdate", "DetachedUpdate", "UpsertInsert", "UpsertUpdate", "Delete", "SetUpdate", "SetDelete", "Transaction"];
    private readonly ActiveEntityBenchmarkLogging logging = new();
    private ActiveEntityBenchmarkStore store;
    private int loggedCount;

    /// <summary>Gets or sets the persistent backend.</summary>
    /// <example><code>benchmark.Engine = "SQLite";</code></example>
    [ParamsSource(nameof(Engines))]
    public string Engine { get; set; }

    /// <summary>Gets or sets the write to measure.</summary>
    /// <example><code>benchmark.Operation = "TrackedUpdate";</code></example>
    [ParamsSource(nameof(Operations))]
    public string Operation { get; set; }

    /// <summary>Gets the backend selection for this run.</summary>
    /// <example><code>var engines = benchmark.Engines;</code></example>
    public IEnumerable<string> Engines => ActiveEntityBenchmarkStore.Engines;

    /// <summary>Gets the write cases configured for this run.</summary>
    /// <example><code>var operations = benchmark.Operations;</code></example>
    public IEnumerable<string> Operations => Environment.GetEnvironmentVariable("BDK_ACTIVEENTITY_WRITE") switch
    {
        null or "" => ActiveEntityBenchmarkStore.Smoke ? ["Insert"] : WriteOperations,
        var operation when WriteOperations.Contains(operation) => [operation],
        _ => throw new InvalidOperationException("Set BDK_ACTIVEENTITY_WRITE to a supported write operation.")
    };

    /// <summary>Seeds the fixture before measurement.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync() => this.store = await ActiveEntityBenchmarkStore.CreateAsync(this.Engine, Rows);

    /// <summary>Times the native equivalent using the provider's ordinary commit boundary.</summary>
    /// <example><code>var affected = await benchmark.NativeAsync();</code></example>
    [Benchmark(Baseline = true)]
    public async Task<long> NativeAsync()
    {
        await using var lease = this.store.Open();
        var key = ActiveEntityBenchmarkStore.Key(0);
        if (lease.Database is { } database)
        {
            var set = database.Set<MaintenanceTicket>();
            var targets = set.Where(ticket => ticket.Status == 0).OrderBy(ticket => ticket.Id).Take(100);
            if (this.Operation is "SetUpdate" or "SetDelete")
            {
                var version = Guid.NewGuid();
                return this.Operation == "SetDelete" ? await targets.ExecuteDeleteAsync() :
                    await targets.ExecuteUpdateAsync(changes => changes.SetProperty(ticket => ticket.Subject, UpdatedSubject)
                        .SetProperty(ticket => ticket.ConcurrencyVersion, version));
            }

            if (this.Operation == "Transaction")
            {
                await using var transaction = await database.Database.BeginTransactionAsync();
                for (var index = 0; index < 10; index++)
                {
                    set.Add(NewTicket());
                    await database.SaveChangesAsync();
                }

                await transaction.CommitAsync();
                return 10;
            }

            var existing = this.Operation switch
            {
                "Insert" => null,
                "UpsertInsert" => await set.SingleOrDefaultAsync(ticket => ticket.Id == ActiveEntityBenchmarkStore.Key(Rows)),
                "DetachedUpdate" => await set.AsNoTracking().SingleAsync(ticket => ticket.Id == key),
                _ => await set.SingleAsync(ticket => ticket.Id == key)
            };
            if (existing is null)
            {
                set.Add(this.NewForOperation());
            }
            else if (this.Operation == "Delete")
            {
                set.Remove(existing);
            }
            else
            {
                existing.Subject = UpdatedSubject;
                if (this.Operation == "DetachedUpdate")
                {
                    set.Attach(existing);
                    database.Entry(existing).Property(ticket => ticket.Subject).IsModified = true;
                }

                existing.ConcurrencyVersion = Guid.NewGuid();
            }

            return await database.SaveChangesAsync();
        }

        return await lease.NativeLiteDbAsync(database =>
        {
            var collection = database.GetCollection<MaintenanceTicket>(ActiveEntityBenchmarkStore.TicketCollection);
            if (this.Operation == "Transaction")
            {
                for (var index = 0; index < 10; index++)
                {
                    InsertNative(database, NewTicket());
                }

                return 10L;
            }

            if (this.Operation is "SetUpdate" or "SetDelete")
            {
                var targets = collection.Query().Where(ticket => ticket.Status == 0).OrderBy(ticket => ticket.Id).Limit(100).ToList();
                foreach (var target in targets)
                {
                    if (this.Operation == "SetDelete")
                    {
                        collection.Delete(target.Id.Value);
                    }
                    else
                    {
                        target.Subject = UpdatedSubject;
                        target.ConcurrencyVersion = Guid.NewGuid();
                        collection.Update(target);
                    }
                }

                return targets.Count;
            }

            var existing = this.Operation switch
            {
                "Insert" => null,
                "UpsertInsert" => collection.FindById(ActiveEntityBenchmarkStore.Key(Rows).Value),
                _ => collection.FindById(key.Value)
            };
            if (existing is null)
            {
                InsertNative(database, this.NewForOperation());
            }
            else if (this.Operation == "Delete")
            {
                collection.Delete(key.Value);
            }
            else
            {
                existing.Subject = UpdatedSubject;
                existing.ConcurrencyVersion = Guid.NewGuid();
                collection.Update(existing);
            }

            return 1L;
        }, write: true);
    }

    /// <summary>Times the public ActiveEntity write or its native set operation.</summary>
    /// <example><code>var affected = await benchmark.ActiveEntityAsync();</code></example>
    [Benchmark]
    public Task<long> ActiveEntityAsync() => this.WriteAsync(publicApi: true);

    /// <summary>Times the corresponding direct provider operation.</summary>
    /// <example><code>var affected = await benchmark.ProviderAsync();</code></example>
    [Benchmark]
    public Task<long> ProviderAsync() => this.WriteAsync(publicApi: false);

    /// <summary>Times the public write with structured operation logging enabled.</summary>
    /// <example><code>var affected = await benchmark.WithLoggingAsync();</code></example>
    [Benchmark]
    public Task<long> WithLoggingAsync() => this.WriteAsync(true, this.logging.Behavior);

    private async Task<long> WriteAsync(bool publicApi, params IActiveEntityBehavior<MaintenanceTicket>[] behaviors)
    {
        await using var lease = this.store.Open();
        var context = lease.Context<MaintenanceTicket, MaintenanceTicketId>(behaviors);
        var provider = context.Provider;
        if (this.Operation is "SetUpdate" or "SetDelete")
        {
            var selection = new Specification<MaintenanceTicket>(ticket => ticket.Status == 0);
            var options = new FindOptions<MaintenanceTicket>(take: 100, orderExpression: ticket => ticket.Id);
            if (this.Operation == "SetDelete")
            {
                var deletion = publicApi ? await MaintenanceTicket.DeleteSetAsync(context, selection, options) :
                    await provider.DeleteSetAsync(selection, options);
                return Required(deletion);
            }

            var update = publicApi
                ? await MaintenanceTicket.UpdateSetAsync(context, selection, set => set.Set(ticket => ticket.Subject, UpdatedSubject), options)
                : await provider.UpdateSetAsync(selection, set => set.Set(ticket => ticket.Subject, UpdatedSubject), options);
            return Required(update);
        }

        if (this.Operation == "Transaction")
        {
            var completed = await MaintenanceTicket.WithTransactionAsync(context, async scope =>
            {
                for (var index = 0; index < 10; index++)
                {
                    var written = publicApi ? await NewTicket().InsertAsync(scope) : await provider.InsertAsync(NewTicket());
                    EnsureSuccess(written);
                }

                return Result.Success();
            });
            EnsureSuccess(completed);
            return 10;
        }

        if (this.Operation is "Insert" or "UpsertInsert")
        {
            var newTicket = this.NewForOperation();
            if (this.Operation == "Insert")
            {
                EnsureSuccess(publicApi ? await newTicket.InsertAsync(context) : await provider.InsertAsync(newTicket));
            }
            else
            {
                EnsureSuccess(publicApi ? await newTicket.UpsertAsync(context) : await provider.UpsertAsync(newTicket));
            }

            return 1;
        }

        var key = ActiveEntityBenchmarkStore.Key(0);
        var existing = Required(await provider.FindOneAsync(key, new FindOptions<MaintenanceTicket> { NoTracking = this.Operation == "DetachedUpdate" }));
        existing.Subject = UpdatedSubject;
        switch (this.Operation)
        {
            case "Delete":
                IResult deleted = publicApi ? await existing.DeleteAsync(context) : await provider.DeleteAsync(existing);
                EnsureSuccess(deleted);
                break;
            case "UpsertUpdate":
                EnsureSuccess(publicApi ? await existing.UpsertAsync(context) : await provider.UpsertAsync(existing));
                break;
            default:
                EnsureSuccess(publicApi ? await existing.UpdateAsync(context) : await provider.UpdateAsync(existing));
                break;
        }

        return 1;
    }

    /// <summary>Verifies mutations and resets affected fixture rows after measurement.</summary>
    /// <example><code>benchmark.Reset();</code></example>
    [IterationCleanup(Targets = [nameof(NativeAsync), nameof(ActiveEntityAsync), nameof(ProviderAsync)])]
    public void Reset() => this.ResetAsync().GetAwaiter().GetResult();

    /// <summary>Checks that operation logging ran before verifying and resetting the stored mutation.</summary>
    /// <example><code>benchmark.ResetLoggedWrite();</code></example>
    [IterationCleanup(Target = nameof(WithLoggingAsync))]
    public void ResetLoggedWrite()
    {
        if (this.logging.Count == this.loggedCount)
        {
            throw new InvalidOperationException("The ActiveEntity write did not log its outcome.");
        }

        this.loggedCount = this.logging.Count;
        this.Reset();
    }

    private async Task ResetAsync()
    {
        await using var lease = this.store.Open();
        var expectedInserts = this.Operation == "Transaction" ? 10 : this.Operation is "Insert" or "UpsertInsert" ? 1 : 0;
        var expectedUpdates = this.Operation == "SetUpdate" ? 100 : this.Operation is "TrackedUpdate" or "DetachedUpdate" or "UpsertUpdate" ? 1 : 0;
        var expectedDeletes = this.Operation == "SetDelete" ? 100 : this.Operation == "Delete" ? 1 : 0;
        if (lease.Database is { } database)
        {
            var set = database.Set<MaintenanceTicket>();
            var inserts = await set.Where(ticket => ticket.Status == InsertedStatus).ExecuteDeleteAsync();
            var updates = await set.Where(ticket => ticket.Subject == UpdatedSubject).ExecuteUpdateAsync(setters =>
                setters.SetProperty(ticket => ticket.Subject, "Inspect maintenance equipment"));
            var missing = Rows - await set.CountAsync();
            Verify(inserts, updates, missing);
            if (missing > 0)
            {
                var ids = (await set.Select(ticket => ticket.Id).ToListAsync()).ToHashSet();
                database.AddRange(Enumerable.Range(0, Rows).Where(index => !ids.Contains(ActiveEntityBenchmarkStore.Key(index)))
                    .Select(ActiveEntityBenchmarkStore.Row));
                await database.SaveChangesAsync();
            }

            return;
        }

        await lease.NativeLiteDbAsync(database =>
        {
            var collection = database.GetCollection<MaintenanceTicket>(ActiveEntityBenchmarkStore.TicketCollection);
            var inserts = collection.DeleteMany(ticket => ticket.Status == InsertedStatus);
            var updated = collection.Find(ticket => ticket.Subject == UpdatedSubject).ToArray();
            foreach (var row in updated)
            {
                row.Subject = "Inspect maintenance equipment";
                collection.Update(row);
            }

            var missing = Rows - collection.Count();
            Verify(inserts, updated.Length, missing);
            if (missing > 0)
            {
                var ids = collection.FindAll().Select(ticket => ticket.Id).ToHashSet();
                collection.InsertBulk(Enumerable.Range(0, Rows).Where(index => !ids.Contains(ActiveEntityBenchmarkStore.Key(index)))
                    .Select(ActiveEntityBenchmarkStore.Row), 1000);
            }

            return true;
        }, write: true);

        void Verify(int inserted, int updated, int deleted)
        {
            if (inserted != expectedInserts || updated != expectedUpdates || deleted != expectedDeletes)
            {
                throw new InvalidOperationException($"Unexpected persisted counts for {this.Operation}: {inserted}, {updated}, {deleted}.");
            }
        }
    }

    /// <summary>Releases the fixture after the selected benchmark case.</summary>
    /// <example><code>await benchmark.CleanupAsync();</code></example>
    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        if (this.store is not null)
        {
            await this.store.DisposeAsync();
        }
    }

    private MaintenanceTicket NewForOperation()
    {
        var ticket = NewTicket();
        if (this.Operation == "UpsertInsert")
        {
            ticket.Id = ActiveEntityBenchmarkStore.Key(Rows);
        }

        return ticket;
    }

    private static MaintenanceTicket NewTicket() => new()
    {
        Subject = "Inserted during benchmark",
        Status = InsertedStatus,
        OpenedAt = ActiveEntityBenchmarkStore.Cutoff,
        ConcurrencyVersion = Guid.NewGuid()
    };

    private static void InsertNative(global::LiteDB.LiteDatabase database, MaintenanceTicket ticket)
    {
        var collection = database.GetCollection<global::LiteDB.BsonDocument>(ActiveEntityBenchmarkStore.TicketCollection, global::LiteDB.BsonAutoId.Guid);
        var document = database.Mapper.ToDocument(ticket);
        LiteDbActiveEntityMapping<MaintenanceTicketId>.PrepareId(ticket, document);
        ticket.Id = MaintenanceTicketId.Create(collection.Insert(document).AsGuid);
    }

    private static T Required<T>(Result<T> result)
    {
        EnsureSuccess(result);
        return result.Value;
    }

    private static void EnsureSuccess(IResult result)
    {
        if (result.IsFailure)
        {
            throw new InvalidOperationException(result.ToString());
        }
    }
}
