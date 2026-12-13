// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Runtime.CompilerServices;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>Tracks the owned transaction and its completion actions for one ActiveEntity DbContext.</summary>
/// <example>
/// <code>
/// var transaction = await provider.BeginTransactionAsync(cancellationToken);
/// if (transaction.IsSuccess)
/// {
///     await transaction.Value.ExecuteScopedAsync(WriteAsync, cancellationToken);
/// }
/// </code>
/// </example>
public sealed class EntityFrameworkActiveEntityTransaction : IDatabaseTransaction
{
    private static readonly ConditionalWeakTable<DbContext, EntityFrameworkActiveEntityTransaction> Transactions = new();
    private static readonly ConditionalWeakTable<DbContext, object> UnrecoverableContexts = new();
    private static readonly ConditionalWeakTable<DbContext, LifecycleWrite> LifecycleWrites = new();
    private readonly List<Action> rollbackActions = [];
    private readonly List<Action> commitActions = [];
    private readonly DbContext context;
    private readonly IDbContextTransaction transaction;
    private bool bulkInsertInProgress;

    private EntityFrameworkActiveEntityTransaction(DbContext context, IDbContextTransaction transaction)
    {
        this.context = context;
        this.transaction = transaction;
    }

    /// <summary>Gets the ActiveEntity transaction currently associated with the context.</summary>
    /// <example><code>var transaction = EntityFrameworkActiveEntityTransaction.Current(context);</code></example>
    public static EntityFrameworkActiveEntityTransaction Current(DbContext context) => Transactions.TryGetValue(context, out var current) ? current : null;

    /// <summary>Checks whether the given EF transaction belongs to this ActiveEntity owner.</summary>
    /// <example><code>var ownsCurrent = transaction.Owns(db.Database.CurrentTransaction);</code></example>
    public bool Owns(IDbContextTransaction transaction) => ReferenceEquals(this.transaction, transaction);

    /// <summary>Checks whether the decorated ActiveEntity bulk call owns recovery for this EF transaction.</summary>
    /// <param name="transaction">The EF transaction used by the native inserter.</param>
    /// <returns>Whether the ActiveEntity call provides the recovery boundary.</returns>
    /// <example><code>var handlesRecovery = activeTransaction.CoversBulkInsert(db.Database.CurrentTransaction);</code></example>
    public bool CoversBulkInsert(IDbContextTransaction transaction) => this.bulkInsertInProgress && this.Owns(transaction);

    /// <summary>Runs the decorated bulk insert under the caller's transaction or operation savepoint.</summary>
    /// <param name="insert">The decorated insert to execute inside the recovery boundary already established by the caller.</param>
    /// <returns>The decorated insert result.</returns>
    /// <example><code>var result = await transaction.ExecuteBulkInsertAsync(() =&gt; inserter.InsertAsync(rows, ct));</code></example>
    public async Task<Result<long>> ExecuteBulkInsertAsync(Func<Task<Result<long>>> insert)
    {
        ArgumentNullException.ThrowIfNull(insert);
        var previous = this.bulkInsertInProgress;
        this.bulkInsertInProgress = true;
        try
        {
            return await insert().AnyContext();
        }
        finally
        {
            this.bulkInsertInProgress = previous;
        }
    }

    /// <summary>Checks whether a write left the context in an unrecoverable state.</summary>
    /// <example><code>var mustDispose = EntityFrameworkActiveEntityTransaction.RequiresDisposal(context);</code></example>
    public static bool RequiresDisposal(DbContext context) => UnrecoverableContexts.TryGetValue(context, out _);

    /// <summary>Prevents further ActiveEntity writes on a context with an uncertain state.</summary>
    /// <example><code>EntityFrameworkActiveEntityTransaction.RequireDisposal(context);</code></example>
    public static void RequireDisposal(DbContext context) => UnrecoverableContexts.GetValue(context, static _ => new object());

    /// <summary>Checks whether the context already has an ActiveEntity row write in progress.</summary>
    /// <example><code>var writeInProgress = EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(context);</code></example>
    public static bool HasLifecycleWrite(DbContext context) => LifecycleWrites.TryGetValue(context, out _);

    /// <summary>Reserves the context for an ActiveEntity row write and its lifecycle callbacks.</summary>
    /// <example><code>using var write = EntityFrameworkActiveEntityTransaction.TryEnterLifecycleWrite(context);</code></example>
    public static IDisposable TryEnterLifecycleWrite(DbContext context)
    {
        var write = new LifecycleWrite(context);
        return LifecycleWrites.TryAdd(context, write) ? write : null;
    }

    /// <summary>Starts a transaction that permits one execution of the delegate.</summary>
    /// <example><code>var transaction = await EntityFrameworkActiveEntityTransaction.BeginAsync(context, cancellationToken);</code></example>
    public static async Task<EntityFrameworkActiveEntityTransaction> BeginAsync(DbContext context, CancellationToken cancellationToken)
    {
        var transaction = new EntityFrameworkActiveEntityTransaction(context, await context.Database.BeginTransactionAsync(cancellationToken));
        Transactions.Add(context, transaction);
        return transaction;
    }

    /// <summary>Registers in-memory work to perform after the database confirms rollback.</summary>
    /// <example><code>transaction.OnRolledBack(RestoreIdentity);</code></example>
    public void OnRolledBack(Action restore) => this.rollbackActions.Add(restore);

    /// <summary>Registers an action to run after the database confirms commit.</summary>
    /// <example><code>transaction.OnCommitted(NotifyWorker);</code></example>
    public void OnCommitted(Action complete) => this.commitActions.Add(complete);

    /// <summary>Returns an action that discards completion handlers added after this point.</summary>
    /// <example><code>var discard = transaction.CaptureCompletionActions();</code></example>
    public Action CaptureCompletionActions()
    {
        var rollbackCount = this.rollbackActions.Count;
        var commitCount = this.commitActions.Count;
        return () =>
        {
            this.rollbackActions.RemoveRange(rollbackCount, this.rollbackActions.Count - rollbackCount);
            this.commitActions.RemoveRange(commitCount, this.commitActions.Count - commitCount);
        };
    }

    /// <inheritdoc />
    public Task ExecuteScopedAsync(Func<Task> action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return action();
    }

    /// <inheritdoc />
    public Task<TEntity> ExecuteScopedAsync<TEntity>(Func<Task<TEntity>> action, CancellationToken cancellationToken = default)
        where TEntity : class, IEntity
    {
        cancellationToken.ThrowIfCancellationRequested();
        return action();
    }

    /// <summary>Commits the transaction and runs in-memory completion actions.</summary>
    /// <example><code>var result = await transaction.CommitAsync(cancellationToken);</code></example>
    public async Task<Result> CommitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (this.context.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
        {
            try
            {
                // PostgreSQL can answer COMMIT with ROLLBACK after a failed statement.
                await this.context.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken).AnyContext();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var preCommitFailure = Result.Failure(new ExceptionError(ex));
                try
                {
                    await this.RollbackAsync().AnyContext();
                }
                catch (Exception rollbackFailure)
                {
                    RequireDisposal(this.context);
                    return preCommitFailure.WithError(new ExceptionError(rollbackFailure));
                }

                return preCommitFailure;
            }
        }

        Exception failure = null;
        Exception disposalFailure = null;
        try
        {
            await this.transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            Transactions.Remove(this.context);
            try { await this.transaction.DisposeAsync(); }
            catch (Exception ex) { disposalFailure = ex; }
        }

        if (failure is not null)
        {
            return Result.Failure(new ActiveEntityCommitOutcomeUnknownError(failure));
        }

        var result = NotifyCommitted(this.commitActions);
        return disposalFailure is null ? result : result.WithError(new ActiveEntityPostCommitError(disposalFailure));
    }

    /// <summary>Runs acknowledgements after a confirmed commit and reports notification failures.</summary>
    /// <example><code>var result = EntityFrameworkActiveEntityTransaction.NotifyCommitted([NotifyWorker]);</code></example>
    public static Result NotifyCommitted(IEnumerable<Action> completion)
    {
        var result = Result.Success();
        foreach (var complete in completion)
        {
            try { complete(); }
            catch (Exception ex)
            {
                result = result.WithError(new ActiveEntityPostCommitError(ex));
            }
        }

        return result;
    }

    /// <summary>Rolls back and restores in-memory state in reverse write order.</summary>
    /// <example><code>await transaction.RollbackAsync();</code></example>
    public async Task RollbackAsync()
    {
        try
        {
            await this.transaction.RollbackAsync(CancellationToken.None);
            for (var index = this.rollbackActions.Count - 1; index >= 0; index--)
            {
                this.rollbackActions[index]();
            }
        }
        finally
        {
            Transactions.Remove(this.context);
            await this.transaction.DisposeAsync();
        }
    }

    private sealed class LifecycleWrite(DbContext context) : IDisposable
    {
        public void Dispose() => LifecycleWrites.Remove(context);
    }
}

/// <summary>Indicates that a commit attempt failed without proving whether the database committed.</summary>
/// <example><code>var reconcile = result.HasError&lt;ActiveEntityCommitOutcomeUnknownError&gt;();</code></example>
public sealed class ActiveEntityCommitOutcomeUnknownError(Exception exception)
    : ResultErrorBase($"The transaction commit outcome is unknown: {exception.Message}");

/// <summary>Indicates that post-commit processing failed after the database confirmed the write.</summary>
/// <example><code>var committed = result.HasError&lt;ActiveEntityPostCommitError&gt;();</code></example>
public sealed class ActiveEntityPostCommitError(Exception exception)
    : ResultErrorBase($"The write committed, but post-commit processing failed: {exception.Message}");
