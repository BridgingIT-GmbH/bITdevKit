// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.EntityFrameworkCore;

/// <summary>Compares generated and primitive GUID key paths against the same relational schema.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityPrimitiveKeyBenchmarks*'</code></example>
[MemoryDiagnoser]
public class ActiveEntityPrimitiveKeyBenchmarks
{
    private ActiveEntityBenchmarkStore store;
    private DbContextOptions<PrimitiveContext> primitiveOptions;
    private int keyOffset;

    /// <summary>Gets or sets the relational backend.</summary>
    /// <example><code>benchmark.Engine = "SQLite";</code></example>
    [ParamsSource(nameof(Engines))]
    public string Engine { get; set; }

    /// <summary>Gets or sets whether to measure a detached write after lookup.</summary>
    /// <example><code>benchmark.Write = true;</code></example>
    [ParamsSource(nameof(WriteModes))]
    public bool Write { get; set; }

    /// <summary>Gets all selected EF Core backends.</summary>
    /// <example><code>var engines = benchmark.Engines;</code></example>
    public IEnumerable<string> Engines => ActiveEntityBenchmarkStore.Engines.Where(engine => engine != "LiteDB");

    /// <summary>Gets the lookup and update variants for this run.</summary>
    /// <example><code>var modes = benchmark.WriteModes;</code></example>
    public IEnumerable<bool> WriteModes => ActiveEntityBenchmarkStore.Smoke ? [false] : [false, true];

    /// <summary>Seeds one database and maps both entity types onto its tables.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        this.store = await ActiveEntityBenchmarkStore.CreateAsync(this.Engine, 10_000);
        await using var lease = this.store.Open();
        var connection = lease.Database.Database.GetConnectionString();
        var builder = new DbContextOptionsBuilder<PrimitiveContext>();
        this.primitiveOptions = this.Engine switch
        {
            "SQLite" => builder.UseSqlite(connection).Options,
            "SQL Server" => builder.UseSqlServer(connection).Options,
            "PostgreSQL" => builder.UseNpgsql(connection).Options,
            _ => throw new InvalidOperationException("The primitive comparison requires a relational provider.")
        };
    }

    /// <summary>Reads or updates through an ActiveEntity mapped with a primitive GUID.</summary>
    /// <example><code>var version = await benchmark.PrimitiveAsync();</code></example>
    [Benchmark(Baseline = true)]
    public async Task<Guid> PrimitiveAsync()
    {
        await using var database = new PrimitiveContext(this.primitiveOptions);
        var provider = new EntityFrameworkActiveEntityProvider<PrimitiveTicket, Guid, PrimitiveContext>(database);
        var context = new ActiveEntityContext<PrimitiveTicket, Guid>(provider, []);
        var key = this.NextKey();
        var ticket = Required(await PrimitiveTicket.FindOneAsync(context, key.Value, new FindOptions<PrimitiveTicket> { NoTracking = true }));
        if (this.Write)
        {
            ticket.Subject = Mutate(ticket.Subject);
            Required(await ticket.UpdateAsync(context));
        }

        return ticket.ConcurrencyVersion;
    }

    /// <summary>Reads or updates through a mapped generated ID with an equivalent primitive value.</summary>
    /// <example><code>var version = await benchmark.GeneratedAsync();</code></example>
    [Benchmark]
    public async Task<Guid> GeneratedAsync()
    {
        await using var lease = this.store.Open();
        var context = lease.Context<MaintenanceTicket, MaintenanceTicketId>();
        var ticket = Required(await MaintenanceTicket.FindOneAsync(context, this.NextKey(),
            new FindOptions<MaintenanceTicket> { NoTracking = true }));
        if (this.Write)
        {
            ticket.Subject = Mutate(ticket.Subject);
            Required(await ticket.UpdateAsync(context));
        }

        return ticket.ConcurrencyVersion;
    }

    /// <summary>Deletes the isolated fixture after measurement.</summary>
    /// <example><code>await benchmark.CleanupAsync();</code></example>
    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        if (this.store is not null)
        {
            await this.store.DisposeAsync();
        }
    }

    private MaintenanceTicketId NextKey() => ActiveEntityBenchmarkStore.Key(this.keyOffset++ % 10_000);

    private static string Mutate(string value) => value == "Changed" ? "Inspected" : "Changed";

    private static T Required<T>(Result<T> result) =>
        result.IsSuccess ? result.Value : throw new InvalidOperationException(result.ToString());

    /// <summary>Maps the primitive key variant onto the generated-ID schema.</summary>
    /// <example><code>await using var database = new PrimitiveContext(options);</code></example>
    public sealed class PrimitiveContext(DbContextOptions<PrimitiveContext> options) : DbContext(options)
    {
        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var ticket = builder.Entity<PrimitiveTicket>();
            ticket.ToTable(nameof(MaintenanceTicket));
            ticket.Ignore(row => row.DomainEvents);
            ticket.Property(row => row.ConcurrencyVersion).IsConcurrencyToken();
            ticket.HasMany(row => row.Notes).WithOne().HasForeignKey(note => note.TicketId).OnDelete(DeleteBehavior.Cascade);
            ticket.Navigation(row => row.Notes).AutoInclude();
            builder.Entity<PrimitiveNote>().ToTable(nameof(TicketNote));
        }
    }

    /// <summary>Represents the ticket baseline with a primitive GUID and equivalent navigations.</summary>
    /// <example><code>var ticket = new PrimitiveTicket { Id = Guid.NewGuid() };</code></example>
    public sealed class PrimitiveTicket : ActiveEntity<PrimitiveTicket, Guid>, IConcurrency
    {
        /// <summary>Gets or sets the stored ticket subject.</summary>
        /// <example><code>ticket.Subject = "Inspected";</code></example>
        public string Subject { get; set; }

        /// <summary>Gets or sets the ticket state.</summary>
        /// <example><code>ticket.Status = 0;</code></example>
        public int Status { get; set; }

        /// <summary>Gets or sets the opened timestamp.</summary>
        /// <example><code>ticket.OpenedAt = DateTime.UtcNow;</code></example>
        public DateTime OpenedAt { get; set; }

        /// <inheritdoc />
        public Guid ConcurrencyVersion { get; set; }

        /// <summary>Gets the auto-included notes for the ticket.</summary>
        /// <example><code>var count = ticket.Notes.Count;</code></example>
        public ICollection<PrimitiveNote> Notes { get; } = new List<PrimitiveNote>();
    }

    /// <summary>Represents the primitive-key mapping of the same note table.</summary>
    /// <example><code>var note = new PrimitiveNote { TicketId = ticket.Id };</code></example>
    public sealed class PrimitiveNote : Entity<Guid>
    {
        /// <summary>Gets or sets the parent key.</summary>
        /// <example><code>note.TicketId = ticket.Id;</code></example>
        public Guid TicketId { get; set; }

        /// <summary>Gets or sets the note text.</summary>
        /// <example><code>note.Text = "Inspected";</code></example>
        public string Text { get; set; }

        /// <summary>Gets or sets the recorded timestamp.</summary>
        /// <example><code>note.RecordedAt = DateTime.UtcNow;</code></example>
        public DateTime RecordedAt { get; set; }
    }
}
