// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Transactions;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

public partial class EntityFrameworkActiveEntityProvider<TEntity, TId, TContext>
    where TEntity : class, IEntity
    where TContext : DbContext
{
    /// <summary>Inserts root rows through the decorated native bulk inserter associated with this context.</summary>
    /// <example><code>var result = await provider.BulkInsertAsync(customers, ct);</code></example>
    public async Task<Result<long>> BulkInsertAsync(IReadOnlyList<TEntity> entities, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(this.context))
        {
            return Result<long>.Failure(ReentrantWriteError());
        }

        if (this.bulkInsertBinding is null || !ReferenceEquals(this.context, this.bulkInsertBinding.Context))
        {
            return Result<long>.Failure(new ActiveEntityBulkInsertNotSupportedError());
        }

        if (EntityFrameworkActiveEntityTransaction.RequiresDisposal(this.context))
        {
            return Precondition("context", "Dispose the context after a failed write recovery.");
        }

        if (Transaction.Current is not null || this.context.Database.GetEnlistedTransaction() is not null ||
            this.context.Database.CreateExecutionStrategy().RetriesOnFailure)
        {
            return Precondition("transaction", "ActiveEntity bulk insert requires a non-ambient transaction and an execution strategy without retries.");
        }

        var databaseTransaction = this.context.Database.CurrentTransaction;
        var transaction = EntityFrameworkActiveEntityTransaction.Current(this.context);
        var ownsTransaction = databaseTransaction is null;
        if (ownsTransaction && transaction is not null)
        {
            return Precondition("transaction", "The ActiveEntity context no longer owns its current database transaction.");
        }

        if (!ownsTransaction && (transaction?.Owns(databaseTransaction) != true || !databaseTransaction.SupportsSavepoints))
        {
            return Precondition("transaction.savepoint", "ActiveEntity bulk insert requires an ActiveEntity-owned transaction with savepoint support.");
        }

        var restore = this.CaptureBulkInsertState(entities);
        var discardCompletion = transaction?.CaptureCompletionActions();
        string savepoint = null;
        var started = false;
        try
        {
            if (ownsTransaction)
            {
                transaction = await EntityFrameworkActiveEntityTransaction.BeginAsync(this.context, ct).AnyContext();
                transaction.OnRolledBack(restore);
            }
            else
            {
                savepoint = $"ae_bulk_{Guid.NewGuid():N}"[..32];
                await databaseTransaction.CreateSavepointAsync(savepoint, ct).AnyContext();
            }

            started = true;
            var result = await transaction.ExecuteBulkInsertAsync(() => this.bulkInsertBinding.Resolve().InsertAsync(entities, ct)).AnyContext();
            if (result.IsFailure)
            {
                return await RecoverAsync(result).AnyContext();
            }

            ct.ThrowIfCancellationRequested();
            if (!ownsTransaction)
            {
                await databaseTransaction.ReleaseSavepointAsync(savepoint, CancellationToken.None).AnyContext();
                transaction.OnRolledBack(restore);
                return result;
            }

            var completion = await transaction.CommitAsync(ct).AnyContext();
            if (completion.HasError<ActiveEntityCommitOutcomeUnknownError>())
            {
                EntityFrameworkActiveEntityTransaction.RequireDisposal(this.context);
            }

            return result.WithMessages(completion.Messages).WithErrors(completion.Errors);
        }
        catch (OperationCanceledException ex)
        {
            var recovery = await RecoverAsync(Result<long>.Success(0)).AnyContext();
            if (recovery.IsFailure)
            {
                ex.Data[nameof(BulkInsertAsync)] = recovery.Errors;
                this.Logger.LogWarning("ActiveEntity bulk insert could not recover after cancellation.");
            }

            throw;
        }
        catch (Exception ex)
        {
            var stage = started ? "provider" : "transaction.begin";
            return await RecoverAsync(Result<long>.Failure(new EntityBulkInsertProviderError(stage,
                this.context.Database.ProviderName, "ActiveEntity bulk insert failed.", ex))).AnyContext();
        }

        async Task<Result<long>> RecoverAsync(Result<long> result)
        {
            if (!started)
            {
                return result;
            }

            var restored = false;
            try
            {
                if (ownsTransaction)
                {
                    await transaction.RollbackAsync().AnyContext();
                }
                else
                {
                    await databaseTransaction.RollbackToSavepointAsync(savepoint, CancellationToken.None).AnyContext();
                    discardCompletion();
                    restore();
                    restored = true;
                    await databaseTransaction.ReleaseSavepointAsync(savepoint, CancellationToken.None).AnyContext();
                }

                return EntityFrameworkActiveEntityTransaction.RequiresDisposal(this.context)
                    ? result.WithError(new InvalidOperationError("Dispose the context after a failed write recovery."))
                    : result;
            }
            catch (Exception ex)
            {
                EntityFrameworkActiveEntityTransaction.RequireDisposal(this.context);
                if (!ownsTransaction && !restored)
                {
                    transaction.OnRolledBack(restore);
                }

                return result.WithError(new EntityBulkInsertProviderError("transaction.rollback",
                    this.context.Database.ProviderName, "ActiveEntity could not roll back the bulk insert. Dispose the context.", ex));
            }
        }
    }

    private Action CaptureBulkInsertState(IReadOnlyList<TEntity> entities)
    {
        var tracked = this.CaptureWriteState(null);
        var snapshots = entities.Select(entity => (Entity: entity, Id: entity.Id,
            Version: (entity as IConcurrency)?.ConcurrencyVersion, Audit: (entity as IAuditable)?.AuditState?.Copy(),
            Events: (entity as IAggregateRoot)?.DomainEvents?.GetAll().ToArray())).ToArray();
        return () =>
        {
            tracked();
            foreach (var snapshot in snapshots)
            {
                snapshot.Entity.Id = snapshot.Id;
                if (snapshot.Entity is IConcurrency versioned)
                {
                    versioned.ConcurrencyVersion = snapshot.Version.GetValueOrDefault();
                }

                if (snapshot.Entity is IAuditable auditable)
                {
                    auditable.AuditState = snapshot.Audit;
                }

                if (snapshot.Entity is IAggregateRoot { DomainEvents: { } events } && snapshot.Events is not null)
                {
                    events.Clear();
                    events.Register(snapshot.Events);
                }
            }
        };
    }

    private static Result<long> Precondition(string stage, string message) =>
        Result<long>.Failure(new EntityBulkInsertPreconditionError(stage, message));
}
