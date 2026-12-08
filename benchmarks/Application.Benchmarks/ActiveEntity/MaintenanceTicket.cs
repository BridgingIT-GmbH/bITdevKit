// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using Microsoft.EntityFrameworkCore;

/// <summary>Represents a maintenance request with a generated ID and an optimistic concurrency token.</summary>
/// <example><code>var ticket = new MaintenanceTicket { Subject = "Inspect the intake valve" };</code></example>
[TypedEntityId<Guid>]
[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
public partial class MaintenanceTicket : ActiveEntity<MaintenanceTicket, MaintenanceTicketId>, IConcurrency
{
    /// <summary>Gets or sets the work description.</summary>
    /// <example><code>ticket.Subject = "Inspect the intake valve";</code></example>
    public string Subject { get; set; }

    /// <summary>Gets or sets the workflow state. Zero denotes an open ticket.</summary>
    /// <example><code>ticket.Status = 0;</code></example>
    public int Status { get; set; }

    /// <summary>Gets or sets when the ticket was opened in UTC.</summary>
    /// <example><code>ticket.OpenedAt = DateTime.UtcNow;</code></example>
    public DateTime OpenedAt { get; set; }

    /// <inheritdoc />
    public Guid ConcurrencyVersion { get; set; }

    /// <summary>Gets the notes included in ticket aggregate reads.</summary>
    /// <example><code>var noteCount = ticket.Notes.Count;</code></example>
    public ICollection<TicketNote> Notes { get; } = new List<TicketNote>();
}

/// <summary>Represents a maintenance note that can be read directly by a typed ticket ID.</summary>
/// <example><code>var note = new TicketNote { TicketId = ticket.Id, Text = "Valve inspected" };</code></example>
[TypedEntityId<Guid>]
[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
public partial class TicketNote : ActiveEntity<TicketNote, TicketNoteId>
{
    /// <summary>Gets or sets the note's parent identifier.</summary>
    /// <example><code>note.TicketId = ticket.Id;</code></example>
    public MaintenanceTicketId TicketId { get; set; }

    /// <summary>Gets or sets the note text.</summary>
    /// <example><code>note.Text = "Valve inspected";</code></example>
    public string Text { get; set; }

    /// <summary>Gets or sets the timestamp used to order notes.</summary>
    /// <example><code>note.RecordedAt = DateTime.UtcNow;</code></example>
    public DateTime RecordedAt { get; set; }
}

/// <summary>Provides named ticket and note filters for benchmark and walkthrough callers.</summary>
/// <example><code>var open = MaintenanceTicket.Query(context).Open().OpenedBefore(cutoff);</code></example>
public static class MaintenanceQueries
{
    /// <summary>Selects open tickets.</summary>
    /// <example><code>var open = query.Open();</code></example>
    public static ActiveEntityQueryBase<MaintenanceTicket, MaintenanceTicketId> Open(
        this ActiveEntityQueryBase<MaintenanceTicket, MaintenanceTicketId> query) =>
        query.Where(ticket => ticket.Status == 0);

    /// <summary>Selects tickets opened before a supplied timestamp.</summary>
    /// <example><code>var overdue = query.OpenedBefore(cutoff);</code></example>
    public static ActiveEntityQueryBase<MaintenanceTicket, MaintenanceTicketId> OpenedBefore(
        this ActiveEntityQueryBase<MaintenanceTicket, MaintenanceTicketId> query, DateTime cutoff) =>
        query.Where(ticket => ticket.OpenedAt < cutoff);

    /// <summary>Selects notes by the parent ticket key without loading the ticket.</summary>
    /// <example><code>var notes = TicketNote.Query(context).ForTicket(ticketId);</code></example>
    public static ActiveEntityQueryBase<TicketNote, TicketNoteId> ForTicket(
        this ActiveEntityQueryBase<TicketNote, TicketNoteId> query, MaintenanceTicketId ticketId) =>
        query.Where(note => note.TicketId == ticketId);

    /// <summary>Adds recent-first ordering and a unique tie breaker.</summary>
    /// <example><code>var page = await query.NewestFirst().Take(25).ToPagedListAsync();</code></example>
    public static ActiveEntityQueryBase<TicketNote, TicketNoteId> NewestFirst(
        this ActiveEntityQueryBase<TicketNote, TicketNoteId> query) =>
        query.OrderByDescending(note => note.RecordedAt).OrderBy(note => note.Id);
}

/// <summary>Maps the benchmark and walkthrough models to relational tables.</summary>
/// <example><code>await using var database = new MaintenanceDbContext(options);</code></example>
public sealed class MaintenanceDbContext(DbContextOptions<MaintenanceDbContext> options) : DbContext(options)
{
    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder builder)
    {
        var ticket = builder.Entity<MaintenanceTicket>();
        ticket.Ignore(row => row.DomainEvents);
        ticket.HasKey(row => row.Id);
        ticket.Property(row => row.Id).HasConversion(id => id.Value, value => MaintenanceTicketId.Create(value)).ValueGeneratedOnAdd();
        ticket.Property(row => row.ConcurrencyVersion).IsConcurrencyToken();
        ticket.HasIndex(row => new { row.Status, row.Id });
        ticket.HasMany(row => row.Notes).WithOne().HasForeignKey(note => note.TicketId).OnDelete(DeleteBehavior.Cascade);
        ticket.Navigation(row => row.Notes).AutoInclude();

        var note = builder.Entity<TicketNote>();
        note.Ignore(row => row.DomainEvents);
        note.HasKey(row => row.Id);
        note.Property(row => row.Id).HasConversion(id => id.Value, value => TicketNoteId.Create(value)).ValueGeneratedOnAdd();
        note.Property(row => row.TicketId).HasConversion(id => id.Value, value => MaintenanceTicketId.Create(value));
        note.HasIndex(row => new { row.TicketId, row.RecordedAt, row.Id });
    }
}
