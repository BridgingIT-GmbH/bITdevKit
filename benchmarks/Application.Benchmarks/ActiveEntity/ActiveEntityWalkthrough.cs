// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Runs a maintenance ticket workflow and its repository comparison against an isolated SQLite file.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --activeentity-walkthrough</code></example>
public static class ActiveEntityWalkthrough
{
    /// <summary>Creates tickets, projects open work, and verifies a transaction and an independently loaded aggregate.</summary>
    /// <example><code>await ActiveEntityWalkthrough.RunAsync();</code></example>
    public static async Task RunAsync()
    {
        await using var store = await ActiveEntityBenchmarkStore.CreateAsync("SQLite", 0);
        await using var application = store.CreateApplicationServices(configuration =>
        {
            configuration.For<MaintenanceTicket, MaintenanceTicketId>()
                .AddLoggingBehavior()
                .UseEntityFrameworkProvider<MaintenanceDbContext>();
            configuration.For<TicketNote, TicketNoteId>()
                .UseEntityFrameworkProvider<MaintenanceDbContext>();
        });
        ActiveEntityConfigurator.SetGlobalServiceProvider(application);
        MaintenanceTicketId id;
        await using (var lease = store.Open())
        {
            var tickets = lease.Context<MaintenanceTicket, MaintenanceTicketId>();
            var notes = lease.Context<TicketNote, TicketNoteId>();
            var active = Required(await CreateTicketAsync("Inspect valve"));
            id = active.Id;

            IGenericRepository<MaintenanceTicket> repository =
                new EntityFrameworkGenericRepository<MaintenanceTicket>(NullLoggerFactory.Instance, lease.Database);
            var baseline = Required(await RepositoryCreateTicketAsync(repository, "Inspect valve"));
            if (baseline.Subject != active.Subject)
            {
                throw new InvalidOperationException("The create handlers returned different ticket data.");
            }

            var cutoff = DateTime.UtcNow.AddDays(1);
            var open = MaintenanceTicket.Query(tickets).Open().OpenedBefore(cutoff);
            var count = Required(await open.CountAsync());
            var projected = await open.OrderBy(ticket => ticket.Id).Take(25).ProjectAllPagedAsync(ticket => ticket.Subject);
            var spec = new Specification<MaintenanceTicket>(ticket => ticket.Status == 0 && ticket.OpenedAt < cutoff);
            var viaRepository = await repository.ProjectAllAsync(spec, ticket => ticket.Subject,
                new FindOptions<MaintenanceTicket>(take: 25, orderExpression: ticket => ticket.Id));
            if (projected.IsFailure || count != await repository.CountAsync(spec) ||
                projected.TotalCount != count || !projected.Value.SequenceEqual(viaRepository))
            {
                throw new InvalidOperationException("The open-ticket selections disagree.");
            }

            var committed = await MaintenanceTicket.WithTransactionAsync(tickets, notes, async (ticketScope, noteScope) =>
            {
                active.Subject = "Valve inspected";
                var updated = await active.UpdateAsync(ticketScope);
                if (updated.IsFailure)
                {
                    return updated;
                }

                return await new TicketNote { TicketId = id, Text = "No leak detected", RecordedAt = DateTime.UtcNow }.InsertAsync(noteScope);
            });
            if (committed.IsFailure)
            {
                throw new InvalidOperationException(committed.ToString());
            }

            var veto = await MaintenanceTicket.WithTransactionAsync(tickets, notes, async (_, noteScope) =>
            {
                var staged = await new TicketNote { TicketId = id, Text = "Unapproved change", RecordedAt = DateTime.UtcNow }.InsertAsync(noteScope);
                return staged.IsFailure ? staged : Result.Failure(new ValidationError("Supervisor approval is required."));
            });
            if (!veto.HasError<ValidationError>())
            {
                throw new InvalidOperationException("Expected the note transaction to roll back.");
            }

            var batch = (await MaintenanceTicket.InsertAsync(tickets, [
                new MaintenanceTicket { Subject = "Batch: check wiring", OpenedAt = DateTime.UtcNow },
                new MaintenanceTicket { Subject = "Batch: check filter", OpenedAt = DateTime.UtcNow }
            ])).ToArray();
            if (batch.Length != 2 || batch.Any(item => item.IsFailure))
            {
                throw new InvalidOperationException("Expected both batch entries to succeed.");
            }

            var queued = Required(await MaintenanceTicket.UpdateSetAsync(tickets,
                new Specification<MaintenanceTicket>(ticket => ticket.Subject.StartsWith("Batch:")),
                set => set.Set(ticket => ticket.Status, 1)));
            if (queued != 2)
            {
                throw new InvalidOperationException("Expected the set update to queue both batch tickets.");
            }

            Console.WriteLine($"Open tickets={count}; projected rows={projected.Value.Count()}; rollback={nameof(ValidationError)}; batch affected={queued}");
        }

        await using var verification = store.Open();
        var ticket = Required(await MaintenanceTicket.FindOneAsync(verification.Context<MaintenanceTicket, MaintenanceTicketId>(), id));
        var page = await TicketNote.Query(verification.Context<TicketNote, TicketNoteId>()).ForTicket(id)
            .NewestFirst().Take(25).ProjectAllPagedAsync(note => note.Text);
        if (ticket.Subject != "Valve inspected" || ticket.Notes.Count != 1 || page.IsFailure ||
            page.TotalCount != 1 || page.Value.Single() != ticket.Notes.Single().Text)
        {
            throw new InvalidOperationException("The aggregate and child query did not agree after commit and rollback.");
        }

        var missing = await MaintenanceTicket.FindOneAsync(verification.Context<MaintenanceTicket, MaintenanceTicketId>(), MaintenanceTicketId.Create());
        if (!missing.HasError<NotFoundError>())
        {
            throw new InvalidOperationException("Expected a typed missing-ticket result.");
        }

        var queuedCount = Required(await MaintenanceTicket.Query(verification.Context<MaintenanceTicket, MaintenanceTicketId>())
            .Where(item => item.Status == 1).CountAsync());
        if (queuedCount != 2)
        {
            throw new InvalidOperationException("The batch status changes were not visible in a fresh scope.");
        }

        Console.WriteLine($"Aggregate notes={ticket.Notes.Count}; direct child total={page.TotalCount}; missing={nameof(NotFoundError)}");
    }

    private static Task<Result<MaintenanceTicket>> CreateTicketAsync(string subject) =>
        new MaintenanceTicket { Subject = subject, OpenedAt = DateTime.UtcNow }.InsertAsync();

    private static async Task<Result<MaintenanceTicket>> RepositoryCreateTicketAsync(
        IGenericRepository<MaintenanceTicket> repository, string subject)
    {
        var ticket = new MaintenanceTicket { Subject = subject, OpenedAt = DateTime.UtcNow, ConcurrencyVersion = Guid.NewGuid() };
        return Result<MaintenanceTicket>.Success(await repository.InsertAsync(ticket));
    }

    private static T Required<T>(Result<T> result) =>
        result.IsSuccess ? result.Value : throw new InvalidOperationException(result.ToString());
}
