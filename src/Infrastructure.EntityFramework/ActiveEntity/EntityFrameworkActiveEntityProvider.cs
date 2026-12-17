// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

/// <summary>
/// Represents entity framework active entity provider.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TId">The id type.</typeparam>
/// <typeparam name="TContext">The context type.</typeparam>
/// <example><code>var provider = new EntityFrameworkActiveEntityProvider&lt;Ticket, TicketId, TicketDbContext&gt;(dbContext);</code></example>
public partial class EntityFrameworkActiveEntityProvider<TEntity, TId, TContext> : IActiveEntityEntityProvider<TEntity, TId>, IActiveEntityBulkInsertProvider<TEntity>, IActiveEntityTransactionalUpdateSetProvider<TEntity>
    where TEntity : class, IEntity
    where TContext : DbContext
{
    private const string NullIdMessage = "Id cannot be null.";

    private readonly EntityFrameworkActiveEntityProviderOptions<TContext, TEntity> options;
    private readonly TContext context;
    private readonly EntityFrameworkBulkInsertBinding<TEntity, TContext> bulkInsertBinding;
    private EntityFrameworkActiveEntityTransaction ownedTransaction;

    private ActiveEntityDeletionPolicy DeletionPolicy => ActiveEntityDeletionScope.GetPolicy(this);

    private enum WriteIntent { Insert, Update, Upsert }

    /// <inheritdoc />
    public bool SupportsTransactionalBehaviors => true;

    /// <inheritdoc />
    public bool SupportsWriteBehaviorCallbacks => true;

    /// <inheritdoc />
    public object TransactionIdentity => ActiveEntityContextScope.GetTransactionIdentity(this.context);

    /// <summary>
    /// Gets the logger.
    /// </summary>
    public ILogger<EntityFrameworkActiveEntityProvider<TEntity, TId, TContext>> Logger { get; }

    /// <summary>
    /// Initializes a new instance of the EntityFrameworkProvider class.
    /// </summary>
    /// <param name="context">The DbContext instance to use for database operations.</param>
    /// <param name="options">Configuration options for the EF provider.</param>
    public EntityFrameworkActiveEntityProvider(
        TContext context,
        EntityFrameworkActiveEntityProviderOptions<TContext, TEntity> options = null) : this(context, options, null) { }

    /// <summary>Creates a provider with an optional native bulk inserter bound to the same context.</summary>
    /// <example><code>var provider = new EntityFrameworkActiveEntityProvider&lt;Customer, CustomerId, AppDbContext&gt;(db, options, bulk);</code></example>
    public EntityFrameworkActiveEntityProvider(
        TContext context, EntityFrameworkActiveEntityProviderOptions<TContext, TEntity> options,
        EntityFrameworkBulkInsertBinding<TEntity, TContext> bulkInsertBinding)
    {
        EnsureArg.IsNotNull(context, nameof(context));

        this.context = context;
        this.bulkInsertBinding = bulkInsertBinding;
        this.options = options ?? new EntityFrameworkActiveEntityProviderOptions<TContext, TEntity>();
        this.Logger = this.options.CreateLogger<EntityFrameworkActiveEntityProvider<TEntity, TId, TContext>>();
    }

    /// <summary>
    /// Initializes a new instance of the EntityFrameworkProvider class using a builder.
    /// </summary>
    /// <param name="context">The DbContext instance to use for database operations.</param>
    /// <param name="optionsBuilder">The builder for configuration options.</param>
    public EntityFrameworkActiveEntityProvider(
        TContext context,
        Builder<EntityFrameworkActiveEntityProviderOptionsBuilder<TContext, TEntity>, EntityFrameworkActiveEntityProviderOptions<TContext, TEntity>> optionsBuilder)
        : this(context, optionsBuilder(new EntityFrameworkActiveEntityProviderOptionsBuilder<TContext, TEntity>()).Build()) { }

    /// <summary>
    /// Inserts an entity into the database.
    /// </summary>
    /// <param name="entity">The entity to insert.</param>
    /// <param name="callbacks">The optional callbacks invoked around the upsert and insert operations.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the inserted entity.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var customer = new Customer { FirstName = "John" };
    /// var result = await provider.InsertAsync(customer);
    /// if (result.IsSuccess) { Console.WriteLine($"Inserted customer with ID: {result.Value.Id}"); }
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> InsertAsync(
        TEntity entity,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
        CancellationToken cancellationToken = default)
    {
        var result = await this.WriteAsync(entity, callbacks, WriteIntent.Insert, cancellationToken).AnyContext();
        return result.IsSuccess && result.Value.action == RepositoryActionResult.Inserted
            ? Result<TEntity>.Success(result.Value.entity)
            : Result<TEntity>.Failure().WithErrors(result.Errors);
    }

    /// <summary>
    /// Updates an existing entity in the database.
    /// </summary>
    /// <param name="entity">The entity to update.</param>
    /// <param name="callbacks">The optional callbacks invoked around the upsert and update operations.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the updated entity, including the saved graph when a merge strategy is configured.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var customer = (await provider.FindOneAsync(customerId)).Value;
    /// customer.FirstName = "Jane";
    /// var result = await provider.UpdateAsync(customer);
    /// if (result.IsSuccess) { Console.WriteLine("Customer updated"); }
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> UpdateAsync(
        TEntity entity,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
        CancellationToken cancellationToken = default)
    {
        var result = await this.WriteAsync(entity, callbacks, WriteIntent.Update, cancellationToken).AnyContext();
        return result.IsSuccess && result.Value.action == RepositoryActionResult.Updated
            ? result.Wrap(result.Value.entity)
            : Result<TEntity>.Failure(result);
    }

    /// <summary>
    /// Updates entities matching the given specification by setting the specified properties.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="set">A builder action to specify which properties to update and their values.</param>
    /// <param name="options">Optional find options (e.g., filtering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the number of affected rows.</returns>
    /// <example>
    /// <code>
    /// var result = await provider.UpdateAsync(
    ///     new Specification&lt;User&gt;(u => u.LastLogin &lt; DateTime.UtcNow.AddYears(-1)),
    ///     set => set
    ///         .Set(u => u.IsActive, false)
    ///         .Set(u => u.Status, "Inactive"));
    /// if (result.IsSuccess) { Console.WriteLine($"Updated {result.Value} users"); }
    /// </code>
    /// </example>
    public async Task<Result<long>> UpdateSetAsync(
        ISpecification<TEntity> specification,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        return await this.UpdateSetAsync([specification], set, options, cancellationToken);
    }

    /// <summary>
    /// Updates entities matching the given specifications by setting the specified properties.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="set">A builder action to specify which properties to update and their values.</param>
    /// <param name="options">Optional find options (e.g., filtering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the number of affected rows.</returns>
    /// <example>
    /// <code>
    /// var specs = new[] {
    ///     new Specification&lt;User&gt;(u => u.IsDeleted),
    ///     new Specification&lt;User&gt;(u => !u.IsActive)
    /// };
    /// var result = await provider.UpdateAsync(
    ///     specs,
    ///     set => set.Set(u => u.Status, "Archived"));
    /// if (result.IsSuccess) { Console.WriteLine($"Archived {result.Value} users"); }
    /// </code>
    /// </example>
    public Task<Result<long>> UpdateSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default) =>
        this.UpdateSetAsync(specifications, set, options, [], cancellationToken);

    /// <inheritdoc />
    /// <example><code>await provider.UpdateSetAsync(specs, set, options, behaviors, ct);</code></example>
    public async Task<Result<long>> UpdateSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options,
        IReadOnlyList<IActiveEntityTransactionalBehavior<TEntity>> behaviors,
        CancellationToken cancellationToken)
    {
        if (EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(this.context))
        {
            return Result<long>.Failure(ReentrantWriteError());
        }

        if (EntityFrameworkActiveEntityTransaction.RequiresDisposal(this.context))
        {
            return Result<long>.Failure(new InvalidOperationError("Dispose the context after a failed write recovery."));
        }

        if (set == null)
        {
            return Result.Failure("Update set cannot be null.");
        }

        try
        {
            var updateBuilder = new EntityFrameworkEntityUpdateSet<TEntity>();
            set(updateBuilder);
            updateBuilder.BindPropertyNames();
            if (this.DeletionPolicy.SoftDeleteEnabled &&
                (updateBuilder.AssignsProperty(nameof(ISoftDeletable.Deleted)) || updateBuilder.AssignsProperty(nameof(IAuditable.AuditState))))
            {
                return Result<long>.Failure(new InvalidOperationError("Set updates cannot change deletion state. Use an explicit entity update."));
            }

            var entityType = this.context.Model.FindEntityType(typeof(TEntity));
            if (updateBuilder.AssignsProperty(nameof(IEntity.Id)) ||
                entityType?.FindPrimaryKey()?.Properties.Any(property => updateBuilder.AssignsProperty(property.Name)) == true)
            {
                return Result<long>.Failure(new InvalidInputError("Set updates cannot change entity identities."));
            }

            var versionProperty = nameof(IConcurrency.ConcurrencyVersion);
            var nextVersion = updateBuilder.Assignments.Count > 0 &&
                this.options.EnableOptimisticConcurrency &&
                typeof(IConcurrency).IsAssignableFrom(typeof(TEntity)) &&
                entityType?.FindProperty(versionProperty)?.IsConcurrencyToken == true
                    ? this.options.VersionGenerator()
                    : (Guid?)null;

            var query = this.BuildQuery(this.context.Set<TEntity>(), options, specifications);

            Task<int> ExecuteAsync() => query.ExecuteUpdateAsync(s =>
            {
                updateBuilder.ApplyTo(s, nextVersion.HasValue ? versionProperty : null);
                if (nextVersion is { } version)
                {
                    s.SetProperty(entity => EF.Property<Guid>(entity, versionProperty), version);
                }
            }, cancellationToken);

            var history = behaviors.OfType<ActiveEntityChangeHistoryBehavior<TEntity, TId, TContext>>().SingleOrDefault();
            if (history?.CapturesUpdateSet != true)
            {
                return Result<long>.Success(await ExecuteAsync());
            }

            if (this.context.ChangeTracker.HasChanges())
            {
                return Result<long>.Failure(new InvalidOperationError(
                    "Save or discard pending changes before capturing set update history."));
            }

            using var write = EntityFrameworkActiveEntityTransaction.TryEnterLifecycleWrite(this.context);
            var restore = this.CaptureWriteState(null);
            var saved = false;
            try
            {
                var affected = 0;
                var result = await this.ExecuteAtomicWriteAsync(async () =>
                {
                    affected = await history.UpdateSetAsync(this.context, query, updateBuilder, ExecuteAsync, cancellationToken);
                    return Result.Success();
                }, cancellationToken);
                if (result.IsFailure) { return Result<long>.Failure(result); }

                saved = true;
                this.CompleteWrite(restore, []);
                return Result<long>.Success(affected);
            }
            finally
            {
                if (!saved) { restore(); }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<long>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Upserts an entity in the database (inserts if new, updates if exists).
    /// </summary>
    /// <param name="entity">The entity to upsert.</param>
    /// <param name="callbacks">The optional callbacks invoked before and after the upsert and selected persistence operation.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the saved entity and the action performed.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var customer = new Customer { Id = Guid.NewGuid(), FirstName = "John" };
    /// var result = await provider.UpsertAsync(customer);
    /// Console.WriteLine($"Action: {result.Value.action}");
    /// </code>
    /// </example>
    public Task<Result<(TEntity entity, RepositoryActionResult action)>> UpsertAsync(
        TEntity entity,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
        CancellationToken cancellationToken = default) =>
        this.WriteAsync(entity, callbacks, WriteIntent.Upsert, cancellationToken);

    private async Task<Result<(TEntity entity, RepositoryActionResult action)>> WriteAsync(
        TEntity entity, ActiveEntityCallbackOptions<TEntity, TId> callbacks, WriteIntent intent, CancellationToken cancellationToken)
    {
        if (entity is null)
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure("Entity cannot be null.");
        }

        if (EntityFrameworkActiveEntityTransaction.RequiresDisposal(this.context))
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure(new InvalidOperationError("Dispose the context after a failed write recovery."));
        }

        using var write = EntityFrameworkActiveEntityTransaction.TryEnterLifecycleWrite(this.context);
        if (write is null)
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure(ReentrantWriteError());
        }

        var isNew = false;
        var id = entity.Id;
        Action restore = null;
        var saved = false;
        try
        {
            restore = this.CaptureWriteState(entity, preferScalarSnapshot: intent == WriteIntent.Update && this.options.MergeStrategy is null);
            var hasKey = !this.IsDefaultId(id);
            var visible = hasKey && intent != WriteIntent.Insert && await this.ById(this.VisibleEntities(forWrite: true), id).AnyAsync(cancellationToken);
            // An explicit false differs from an untouched null flag and requests restoration.
            // Keep configured query filters when looking up that retained row.
            var restoring = !visible && hasKey && intent == WriteIntent.Update && this.DeletionPolicy.GetDeletedState(entity) == false &&
                await this.ById(this.context.Set<TEntity>(), id).AnyAsync(cancellationToken);
            var exists = visible || restoring || (hasKey && intent != WriteIntent.Update &&
                await this.ById(this.context.Set<TEntity>().IgnoreQueryFilters(), id).AnyAsync(cancellationToken));
            if (exists && intent == WriteIntent.Insert)
            {
                return Result<(TEntity, RepositoryActionResult)>.Failure(new ConflictError("The entity already exists."));
            }

            isNew = !exists;
            if ((!visible && !restoring && !isNew) || (isNew && intent == WriteIntent.Update))
            {
                return Result<(TEntity, RepositoryActionResult)>.Failure(new NotFoundError("The entity was not found."));
            }

            var completion = new List<Action>();
            var beforeWrite = await this.InvokeCallbackAsync(callbacks?.BeforeWriteAsync, cancellationToken);
            if (beforeWrite.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure(beforeWrite); }

            var result = await this.StageBehaviorsAsync(callbacks, entity, true, completion, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure().WithErrors(result.Errors); }

            result = await this.InvokeCallbackAsync(callbacks?.BeforeUpsertAsync, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure().WithErrors(result.Errors); }

            result = await this.InvokeCallbackAsync(isNew ? callbacks?.BeforeInsertAsync : callbacks?.BeforeUpdateAsync, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure().WithErrors(result.Errors); }

            var stored = Result<TEntity>.Success(entity);
            var hasOriginalValues = false;
            if (isNew)
            {
                this.HandleInsert(entity);
            }
            else
            {
                (stored, hasOriginalValues) = await this.HandleUpdateAsync(entity, intent, restoring, cancellationToken);
                if (stored.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure(stored); }
            }

            result = await this.InvokeCallbackAsync(isNew ? callbacks?.AfterInsertAsync : callbacks?.AfterUpdateAsync, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure().WithErrors(result.Errors); }

            result = await this.InvokeCallbackAsync(callbacks?.AfterUpsertAsync, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure().WithErrors(result.Errors); }

            if (this.Logger.IsEnabled(LogLevel.Trace))
            {
                foreach (var entry in this.context.ChangeTracker.Entries())
                {
                    TypedLogger.LogEntityState(this.Logger, Constants.LogKey, entry.Entity.GetType().Name, entry.IsKeySet, entry.State);
                }
            }

            var action = isNew ? RepositoryActionResult.Inserted : RepositoryActionResult.Updated;
            var flushKey = isNew && callbacks?.TransactionalBehaviors?.Any(b => b.RequiresGeneratedKey) == true &&
                !this.context.Entry(stored.Value).IsKeySet;

            async Task<Result> SaveAsync()
            {
                if (flushKey)
                {
                    await this.context.SaveChangesAsync(cancellationToken);
                }

                var staged = await this.StageBehaviorsAsync(callbacks, entity, false, completion, cancellationToken,
                    stored.Value, action, hasOriginalValues, transactionValidated: flushKey);
                if (staged.IsFailure) { return staged; }

                await this.context.SaveChangesAsync(cancellationToken);
                return Result.Success();
            }

            result = flushKey
                ? await this.ExecuteAtomicWriteAsync(SaveAsync, cancellationToken)
                : await SaveAsync();
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure(result); }

            saved = true;
            var completed = this.CompleteWrite(restore, completion);
            var outcome = stored.Wrap((stored.Value, action));
            return Result<(TEntity, RepositoryActionResult)>.Merge(outcome, beforeWrite, completed);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure(new ConcurrencyError(ex.Message));
        }
        catch (DbUpdateException ex) when (isNew && !this.IsDefaultId(id) && !ex.IsTransientException())
        {
            if (await this.ById(this.context.Set<TEntity>().IgnoreQueryFilters(), id).AnyAsync(cancellationToken))
            {
                return Result<(TEntity, RepositoryActionResult)>.Failure(new ConflictError("The entity already exists."));
            }

            return Result<(TEntity, RepositoryActionResult)>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
        finally
        {
            if (!saved) { restore?.Invoke(); }
        }
    }

    private bool HasExternalTransaction() =>
        Transaction.Current is not null || this.context.Database.GetEnlistedTransaction() is not null ||
        (this.context.Database.CurrentTransaction is { } current &&
            EntityFrameworkActiveEntityTransaction.Current(this.context)?.Owns(current) != true);

    // A generated key or set update needs two database writes. Preserve earlier work in an owned transaction.
    private async Task<Result> ExecuteAtomicWriteAsync(Func<Task<Result>> write, CancellationToken cancellationToken)
    {
        if (this.HasExternalTransaction())
        {
            return Result.Failure(new InvalidOperationError("Transactional ActiveEntity behaviors require an owned ActiveEntity transaction."));
        }

        var current = this.context.Database.CurrentTransaction;
        if (current is null)
        {
            await using var transaction = await this.context.Database.BeginTransactionAsync(cancellationToken);
            var result = await write();
            if (result.IsSuccess) { await transaction.CommitAsync(cancellationToken); }

            return result;
        }

        if (!current.SupportsSavepoints)
        {
            return Result.Failure(new InvalidOperationError("This ActiveEntity write requires transaction savepoints."));
        }

        var savepoint = Guid.NewGuid().ToString("N");
        await current.CreateSavepointAsync(savepoint, cancellationToken);
        var completed = false;
        try
        {
            var result = await write();
            if (result.IsSuccess)
            {
                await current.ReleaseSavepointAsync(savepoint, cancellationToken);
                completed = true;
            }

            return result;
        }
        finally
        {
            if (!completed)
            {
                try
                {
                    await current.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                    await current.ReleaseSavepointAsync(savepoint, CancellationToken.None);
                }
                catch
                {
                    EntityFrameworkActiveEntityTransaction.RequireDisposal(this.context);
                    throw;
                }
            }
        }
    }

    private async Task<Result> StageBehaviorsAsync(ActiveEntityCallbackOptions<TEntity, TId> callbacks,
        TEntity entity, bool before, List<Action> completion, CancellationToken cancellationToken,
        TEntity target = null, RepositoryActionResult action = RepositoryActionResult.None,
        bool hasOriginalValues = false, bool transactionValidated = false)
    {
        if (callbacks?.TransactionalBehaviors is not { Count: > 0 } behaviors)
        {
            return Result.Success();
        }

        if (!transactionValidated && this.HasExternalTransaction())
        {
            return Result.Failure(new InvalidOperationError("Transactional ActiveEntity behaviors require an owned ActiveEntity transaction."));
        }

        foreach (var behavior in behaviors)
        {
            var staged = target is null
                ? await behavior.StageAsync(entity, this.context, before, cancellationToken)
                : await behavior.StageWriteAsync(entity, target, action, this.context, hasOriginalValues, cancellationToken);
            if (staged.IsFailure) { return Result.Failure().WithErrors(staged.Errors); }

            if (staged.Value is not null) { completion.Add(staged.Value); }
        }

        return Result.Success();
    }

    private Result CompleteWrite(Action restore, List<Action> completion)
    {
        if (EntityFrameworkActiveEntityTransaction.Current(this.context) is { } transaction)
        {
            transaction.OnRolledBack(restore);
            foreach (var action in completion) { transaction.OnCommitted(action); }

            return Result.Success();
        }

        return EntityFrameworkActiveEntityTransaction.NotifyCommitted(completion);
    }

    private Task<Result> InvokeCallbackAsync(
        Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> callback, CancellationToken cancellationToken) =>
        callback?.Invoke(this, cancellationToken) ?? Task.FromResult(Result.Success());

    private static InvalidOperationError ReentrantWriteError() =>
        new("An EF ActiveEntity lifecycle callback cannot write or complete a transaction on its write context.");

    /// <summary>
    /// Deletes an entity from the database.
    /// </summary>
    /// <param name="entity">The entity to delete.</param>
    /// <param name="callbacks">The optional callbacks invoked before and after deletion.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result indicating success or failure.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var customer = (await provider.FindOneAsync(customerId)).Value;
    /// var result = await provider.DeleteAsync(customer);
    /// if (result.IsSuccess) { Console.WriteLine("Customer deleted"); }
    /// </code>
    /// </example>
    public async Task<Result> DeleteAsync(
        TEntity entity,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
        CancellationToken cancellationToken = default) =>
        await this.DeleteEntityAsync(entity, callbacks, cancellationToken);

    private async Task<Result<RepositoryActionResult>> DeleteEntityAsync(
        TEntity entity, ActiveEntityCallbackOptions<TEntity, TId> callbacks, CancellationToken cancellationToken)
    {
        if (entity?.Id is null)
        {
            return Result<RepositoryActionResult>.Failure("Entity or Id cannot be null.");
        }

        var configured = this.DeletionPolicy.ValidateDeletion(entity);
        if (configured.IsFailure) return Result<RepositoryActionResult>.Failure(configured);

        if (EntityFrameworkActiveEntityTransaction.RequiresDisposal(this.context))
        {
            return Result<RepositoryActionResult>.Failure(new InvalidOperationError("Dispose the context after a failed write recovery."));
        }

        using var write = EntityFrameworkActiveEntityTransaction.TryEnterLifecycleWrite(this.context);
        if (write is null)
        {
            return Result<RepositoryActionResult>.Failure(ReentrantWriteError());
        }

        var restore = this.CaptureWriteState(entity);
        var saved = false;
        try
        {
            var completion = new List<Action>();
            var beforeWrite = await this.InvokeCallbackAsync(callbacks?.BeforeWriteAsync, cancellationToken);
            if (beforeWrite.IsFailure) { return Result<RepositoryActionResult>.Failure(beforeWrite); }

            var result = await this.StageBehaviorsAsync(callbacks, entity, true, completion, cancellationToken);
            if (result.IsFailure) { return Result<RepositoryActionResult>.Failure().WithErrors(result.Errors); }

            result = await this.InvokeCallbackAsync(callbacks?.BeforeDeleteAsync, cancellationToken);
            if (result.IsFailure) { return Result<RepositoryActionResult>.Failure().WithErrors(result.Errors); }

            var stored = await this.ById(this.VisibleEntities(forWrite: true), entity.Id).FirstOrDefaultAsync(cancellationToken);
            if (stored is null) { return Result<RepositoryActionResult>.Failure(new NotFoundError("The entity was not found.")); }

            if (this.DeletionPolicy.SoftDeleteEnabled)
            {
                var deletion = this.DeletionPolicy.MarkDeleted(stored);
                if (deletion.IsFailure)
                {
                    return Result<RepositoryActionResult>.Failure(deletion);
                }

                if (this.DeletionPolicy.Kind == ActiveEntityDeletionKind.DeletedFlag && !ReferenceEquals(stored, entity))
                {
                    completion.Add(() => ((ISoftDeletable)entity).SetDeleted());
                }

                this.ApplyConcurrency(stored, entity);
            }
            else
            {
                this.context.Set<TEntity>().Remove(stored);
                if (entity is IConcurrency concurrency && this.options.EnableOptimisticConcurrency &&
                    this.context.Entry(stored).Property(nameof(IConcurrency.ConcurrencyVersion)).Metadata.IsConcurrencyToken)
                {
                    this.context.Entry(stored).Property(nameof(IConcurrency.ConcurrencyVersion)).OriginalValue = concurrency.ConcurrencyVersion;
                }
            }

            result = await this.InvokeCallbackAsync(callbacks?.AfterDeleteAsync, cancellationToken);
            if (result.IsFailure) { return Result<RepositoryActionResult>.Failure().WithErrors(result.Errors); }

            result = await this.StageBehaviorsAsync(callbacks, entity, false, completion, cancellationToken);
            if (result.IsFailure) { return Result<RepositoryActionResult>.Failure().WithErrors(result.Errors); }

            await this.context.SaveChangesAsync(cancellationToken);
            saved = true;
            return Result<RepositoryActionResult>.Merge(Result<RepositoryActionResult>.Success(RepositoryActionResult.Deleted), beforeWrite,
                this.CompleteWrite(restore, completion));
        }
        catch (DbUpdateConcurrencyException ex)
        {
            return Result<RepositoryActionResult>.Failure(new ConcurrencyError(ex.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<RepositoryActionResult>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
        finally
        {
            if (!saved) { restore(); }
        }
    }

    /// <summary>
    /// Deletes an entity by its ID from the database.
    /// </summary>
    /// <param name="id">The ID of the entity to delete.</param>
    /// <param name="callbacks">The optional callbacks invoked before and after deletion.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the action performed (Deleted/None/NotFound).</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var result = await provider.DeleteAsync(customerId);
    /// if (result.IsSuccess && result.Value == RepositoryActionResult.Deleted) { Console.WriteLine("Customer deleted"); }
    /// </code>
    /// </example>
    public async Task<Result<RepositoryActionResult>> DeleteAsync(
        object id,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
        CancellationToken cancellationToken = default)
    {
        if (EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(this.context))
        {
            return Result<RepositoryActionResult>.Failure(ReentrantWriteError());
        }

        if (id is null)
        {
            return Result<RepositoryActionResult>.Failure(NullIdMessage, new InvalidInputError(NullIdMessage, nameof(id)));
        }

        try
        {
            var entity = await this.ById(this.VisibleEntities(), id).FirstOrDefaultAsync(cancellationToken);
            return entity is null
                ? Result<RepositoryActionResult>.Failure(RepositoryActionResult.NotFound).WithError(new NotFoundError("The entity was not found."))
                : await this.DeleteEntityAsync(entity, callbacks, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<RepositoryActionResult>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Deletes entities matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the number of deleted rows.</returns>
    /// <example>
    /// <code>
    /// var result = await provider.DeleteAsync(
    ///     new Specification&lt;User&gt;(u => u.IsDeleted));
    /// if (result.IsSuccess) { Console.WriteLine($"Deleted {result.Value} users"); }
    /// </code>
    /// </example>
    public async Task<Result<long>> DeleteSetAsync(
        ISpecification<TEntity> specification,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        return await this.DeleteSetAsync([specification], options, cancellationToken);
    }

    /// <summary>
    /// Deletes entities matching the given specifications.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the number of deleted rows.</returns>
    /// <example>
    /// <code>
    /// var specs = new[] {
    ///     new Specification&lt;User&gt;(u => u.IsDeleted),
    ///     new Specification&lt;User&gt;(u => u.LastLogin &lt; DateTime.UtcNow.AddYears(-5))
    /// };
    /// var result = await provider.DeleteAsync(specs);
    /// if (result.IsSuccess) { Console.WriteLine($"Deleted {result.Value} users"); }
    /// </code>
    /// </example>
    public async Task<Result<long>> DeleteSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        if (this.DeletionPolicy.SoftDeleteEnabled ||
            this.DeletionPolicy.Kind == ActiveEntityDeletionKind.Unconfigured &&
            (typeof(IAuditable).IsAssignableFrom(typeof(TEntity)) || typeof(ISoftDeletable).IsAssignableFrom(typeof(TEntity))))
        {
            return Result<long>.Failure(new InvalidOperationError("Set deletion requires an explicitly configured physical-delete policy."));
        }

        if (EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(this.context))
        {
            return Result<long>.Failure(ReentrantWriteError());
        }

        if (EntityFrameworkActiveEntityTransaction.RequiresDisposal(this.context))
        {
            return Result<long>.Failure(new InvalidOperationError("Dispose the context after a failed write recovery."));
        }

        try
        {
            var query = this.BuildQuery(this.context.Set<TEntity>(), options, specifications);
            var affected = await query.ExecuteDeleteAsync(cancellationToken);

            return Result<long>.Success(affected);
        }
        catch (Exception ex) when (!ex.IsTransientException())
        {
            return Result<long>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Finds a single entity by its ID.
    /// </summary>
    /// <param name="id">The ID of the entity to find.</param>
    /// <param name="options">Optional find options (e.g., includes, no-tracking).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the found entity or null.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var result = await provider.FindOneAsync(customerId);
    /// if (result.IsSuccess && result.Value != null) { Console.WriteLine(result.Value.FirstName); }
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> FindOneAsync(object id, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        if (id is null)
        {
            return Result<TEntity>.Failure(NullIdMessage, new InvalidInputError(NullIdMessage, nameof(id)));
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var entity = await this.BuildQuery(this.ById(this.context.Set<TEntity>(), id), options, applyPaging: false).FirstOrDefaultAsync(cancellationToken);
            return Result<TEntity>.SuccessIf(entity != null, entity, new NotFoundError());
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<TEntity>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Finds a single entity matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter the entity.</param>
    /// <param name="options">Optional find options (e.g., includes, no-tracking).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the found entity or null.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.FindOneAsync(spec);
    /// if (result.IsSuccess && result.Value != null) { Console.WriteLine(result.Value.FirstName); }
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> FindOneAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entity = (await this.FindAllAsync([specification], options, cancellationToken).AnyContext()).Value.FirstOrDefault();

        return Result<TEntity>.SuccessIf(entity != null, entity, new NotFoundError());
    }

    /// <summary>
    /// Finds a single entity matching the given specifications.
    /// </summary>
    /// <param name="specifications">The specifications to filter the entity.</param>
    /// <param name="options">Optional find options (e.g., includes, no-tracking).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the found entity or null.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.FindOneAsync(specs);
    /// if (result.IsSuccess && result.Value != null) { Console.WriteLine(result.Value.FirstName); }
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> FindOneAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entity = (await this.FindAllAsync(specifications, options, cancellationToken).AnyContext()).Value.FirstOrDefault();

        return Result<TEntity>.SuccessIf(entity != null, entity, new NotFoundError());
    }

    /// <summary>
    /// Finds all entities matching the given options.
    /// </summary>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var options = new FindOptions&lt;Customer&gt; { Take = 10 };
    /// var result = await provider.FindAllAsync(options);
    /// if (result.IsSuccess) { foreach (var customer in result.Value) { Console.WriteLine(customer.FirstName); } }
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TEntity>>> FindAllAsync(IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        return await this.FindAllAsync(specifications: null, options, cancellationToken).AnyContext();
    }

    /// <summary>
    /// Finds all entities matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.FindAllAsync(spec);
    /// if (result.IsSuccess) { foreach (var customer in result.Value) { Console.WriteLine(customer.FirstName); } }
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TEntity>>> FindAllAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        return await this.FindAllAsync([specification], options, cancellationToken).AnyContext();
    }

    /// <summary>
    /// Finds all entities matching the given specifications.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.FindAllAsync(specs);
    /// if (result.IsSuccess) { foreach (var customer in result.Value) { Console.WriteLine(customer.FirstName); } }
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TEntity>>> FindAllAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var query = this.BuildQuery(this.context.Set<TEntity>(), options, specifications);
            var entities = await query
                .ToListAsync(cancellationToken).AnyContext();
            return Result<IEnumerable<TEntity>>.Success(entities);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<IEnumerable<TEntity>>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Finds all entities matching the given options with pagination.
    /// </summary>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged entities and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var options = new FindOptions&lt;Customer&gt; { Skip = 10, Take = 5 };
    /// var result = await provider.FindAllPagedAsync(options);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TEntity>> FindAllPagedAsync(IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.FindAllPagedAsync([], options, cancellationToken);

    /// <summary>
    /// Finds all entities matching the given specification with pagination.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged entities and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.FindAllPagedAsync(spec);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TEntity>> FindAllPagedAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.FindAllPagedAsync([specification], options, cancellationToken);

    /// <summary>
    /// Finds all entities matching the given specifications with pagination.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged entities and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.FindAllPagedAsync(specs);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TEntity>> FindAllPagedAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.FindPageAsync(
            specifications, options,
            static (query, ct) => query.ToListAsync(ct),
            cancellationToken);

    /// <summary>
    /// Projects all entities to a specified type.
    /// </summary>
    /// <typeparam name="TProjection">The type to project to.</typeparam>
    /// <param name="projection">The projection expression.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the projected entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var result = await provider.ProjectAllAsync(c => c.FirstName);
    /// if (result.IsSuccess) { foreach (var name in result.Value) { Console.WriteLine(name); } }
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TProjection>>> ProjectAllAsync<TProjection>(Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var query = this.BuildQuery(this.context.Set<TEntity>(), options);
            var projected = await query
                .Select(projection)
                .ToListAsync(cancellationToken).AnyContext();
            return Result<IEnumerable<TProjection>>.Success(projected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<IEnumerable<TProjection>>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Projects all entities matching the given specification to a specified type.
    /// </summary>
    /// <typeparam name="TProjection">The type to project to.</typeparam>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="projection">The projection expression.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the projected entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.ProjectAllAsync(spec, c => c.FirstName);
    /// if (result.IsSuccess) { foreach (var name in result.Value) { Console.WriteLine(name); } }
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TProjection>>> ProjectAllAsync<TProjection>(ISpecification<TEntity> specification, Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        return await this.ProjectAllAsync([specification], projection, options, cancellationToken).AnyContext();
    }

    /// <summary>
    /// Projects all entities matching the given specifications to a specified type.
    /// </summary>
    /// <typeparam name="TProjection">The type to project to.</typeparam>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="projection">The projection expression.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the projected entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.ProjectAllAsync(specs, c => c.FirstName);
    /// if (result.IsSuccess) { foreach (var name in result.Value) { Console.WriteLine(name); } }
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TProjection>>> ProjectAllAsync<TProjection>(IEnumerable<ISpecification<TEntity>> specifications, Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var query = this.BuildQuery(this.context.Set<TEntity>(), options, specifications);
            var projected = await query
                .Select(projection)
                .ToListAsync(cancellationToken).AnyContext();
            return Result<IEnumerable<TProjection>>.Success(projected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<IEnumerable<TProjection>>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Projects all entities to a specified type with pagination.
    /// </summary>
    /// <typeparam name="TProjection">The type to project to.</typeparam>
    /// <param name="projection">The projection expression.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged projected entities and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var options = new FindOptions&lt;Customer&gt; { Skip = 10, Take = 5 };
    /// var result = await provider.ProjectAllPagedAsync(c => c.FirstName, options);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TProjection>> ProjectAllPagedAsync<TProjection>(Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.ProjectAllPagedAsync([], projection, options, cancellationToken);

    /// <summary>
    /// Projects all entities matching the given specification to a specified type with pagination.
    /// </summary>
    /// <typeparam name="TProjection">The type to project to.</typeparam>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="projection">The projection expression.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged projected entities and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.ProjectAllPagedAsync(spec, c => c.FirstName);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TProjection>> ProjectAllPagedAsync<TProjection>(ISpecification<TEntity> specification, Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.ProjectAllPagedAsync([specification], projection, options, cancellationToken);

    /// <summary>
    /// Projects all entities matching the given specifications to a specified type with pagination.
    /// </summary>
    /// <typeparam name="TProjection">The type to project to.</typeparam>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="projection">The projection expression.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged projected entities and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.ProjectAllPagedAsync(specs, c => c.FirstName);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TProjection>> ProjectAllPagedAsync<TProjection>(IEnumerable<ISpecification<TEntity>> specifications, Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.FindPageAsync(
            specifications, options,
            (query, ct) => query.Select(projection).ToListAsync(ct),
            cancellationToken);

    /// <summary>
    /// Checks if any entities exist matching the given options.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing a boolean indicating if entities exist.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var result = await provider.ExistsAsync();
    /// if (result.IsSuccess && result.Value) { Console.WriteLine("Entities exist"); }
    /// </code>
    /// </example>
    public async Task<Result<bool>> ExistsAsync(CancellationToken cancellationToken = default)
    {
        var count = await this.CountAsync(cancellationToken: cancellationToken).AnyContext();

        return Result<bool>.Success(count.Value > 0);
    }

    /// <summary>
    /// Checks if an entity exists by its ID.
    /// </summary>
    /// <param name="id">The ID of the entity.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing a boolean indicating if the entity exists.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var result = await provider.ExistsAsync(customerId);
    /// if (result.IsSuccess && result.Value) { Console.WriteLine("Entity exists"); }
    /// </code>
    /// </example>
    public async Task<Result<bool>> ExistsAsync(object id, CancellationToken cancellationToken = default)
    {
        if (id is null)
        {
            return Result<bool>.Failure(NullIdMessage, new InvalidInputError(NullIdMessage, nameof(id)));
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var exists = await this.ById(this.VisibleEntities(), id).AnyAsync(cancellationToken);
            return Result<bool>.Success(exists);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<bool>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Checks if any entities exist matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing a boolean indicating if entities exist.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.ExistsAsync(spec);
    /// if (result.IsSuccess && result.Value) { Console.WriteLine("Matching entities exist"); }
    /// </code>
    /// </example>
    public async Task<Result<bool>> ExistsAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var count = await this.CountAsync(specification, options, cancellationToken).AnyContext();

        return Result<bool>.Success(count.Value > 0);
    }

    /// <summary>
    /// Checks if any entities exist matching the given specifications.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing a boolean indicating if entities exist.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.ExistsAsync(specs);
    /// if (result.IsSuccess && result.Value) { Console.WriteLine("Matching entities exist"); }
    /// </code>
    /// </example>
    public async Task<Result<bool>> ExistsAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var count = await this.CountAsync(specifications, options, cancellationToken).AnyContext();

        return Result<bool>.Success(count.Value > 0);
    }

    /// <summary>
    /// Counts entities matching the given options.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the count of entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var result = await provider.CountAsync();
    /// if (result.IsSuccess) { Console.WriteLine($"Total entities: {result.Value}"); }
    /// </code>
    /// </example>
    public async Task<Result<long>> CountAsync(CancellationToken cancellationToken = default)
    {
        return await this.CountAsync(specifications: null, cancellationToken: cancellationToken).AnyContext();
    }

    /// <summary>
    /// Counts entities matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the count of entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.CountAsync(spec);
    /// if (result.IsSuccess) { Console.WriteLine($"Matching entities: {result.Value}"); }
    /// </code>
    /// </example>
    public async Task<Result<long>> CountAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        return await this.CountAsync([specification], options, cancellationToken).AnyContext();
    }

    /// <summary>
    /// Counts entities matching the given specifications.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the count of entities.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.CountAsync(specs);
    /// if (result.IsSuccess) { Console.WriteLine($"Matching entities: {result.Value}"); }
    /// </code>
    /// </example>
    public async Task<Result<long>> CountAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var query = this.BuildQuery(this.context.Set<TEntity>(), options, specifications);
            var count = await query.LongCountAsync(cancellationToken).AnyContext();

            return Result<long>.Success(count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<long>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Finds all entity IDs matching the given options.
    /// </summary>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entity IDs.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var result = await provider.FindAllIdsAsync();
    /// if (result.IsSuccess) { foreach (var id in result.Value) { Console.WriteLine(id); } }
    /// </code>
    /// </example>
    public Task<Result<IEnumerable<TId>>> FindAllIdsAsync(IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.FindAllIdsAsync(specifications: null, options, cancellationToken);

    /// <summary>
    /// Finds all entity IDs matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entity IDs.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.FindAllIdsAsync(spec);
    /// if (result.IsSuccess) { foreach (var id in result.Value) { Console.WriteLine(id); } }
    /// </code>
    /// </example>
    public Task<Result<IEnumerable<TId>>> FindAllIdsAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.FindAllIdsAsync([specification], options, cancellationToken);

    /// <summary>
    /// Finds all entity IDs matching the given specifications.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entity IDs.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.FindAllIdsAsync(specs);
    /// if (result.IsSuccess) { foreach (var id in result.Value) { Console.WriteLine(id); } }
    /// </code>
    /// </example>
    public Task<Result<IEnumerable<TId>>> FindAllIdsAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.ProjectAllAsync(specifications, entity => (TId)entity.Id, options, cancellationToken);

    /// <summary>
    /// Finds all entity IDs matching the given options with pagination.
    /// </summary>
    /// <param name="options">Optional find options (e.g., paging, ordering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged entity IDs and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var options = new FindOptions&lt;Customer&gt; { Skip = 10, Take = 5 };
    /// var result = await provider.FindAllIdsPagedAsync(options);
    /// if (result.IsSuccess) { Console.WriteLine($"Total IDs: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TId>> FindAllIdsPagedAsync(IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.FindAllIdsPagedAsync([], options, cancellationToken);

    /// <summary>
    /// Finds all entity IDs matching the given specification with pagination.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged entity IDs and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var spec = new Specification&lt;Customer&gt;(c => c.LastName == "Doe");
    /// var result = await provider.FindAllIdsPagedAsync(spec);
    /// if (result.IsSuccess) { Console.WriteLine($"Total IDs: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TId>> FindAllIdsPagedAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.FindAllIdsPagedAsync([specification], options, cancellationToken);

    /// <summary>
    /// Finds all entity IDs matching the given specifications with pagination.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="options">Optional find options (e.g., paging, ordering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged entity IDs and total count.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var specs = new[] { new Specification&lt;Customer&gt;(c => c.LastName == "Doe") };
    /// var result = await provider.FindAllIdsPagedAsync(specs);
    /// if (result.IsSuccess) { Console.WriteLine($"Total IDs: {result.Value.TotalCount}"); }
    /// </code>
    /// </example>
    public Task<ResultPaged<TId>> FindAllIdsPagedAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        this.ProjectAllPagedAsync(specifications, entity => (TId)entity.Id, options, cancellationToken);

    /// <summary>
    /// Begins a database transaction.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the transaction object.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var result = await provider.BeginTransactionAsync();
    /// if (result.IsSuccess) { var transaction = result.Value; /* Use transaction */ }
    /// </code>
    /// </example>
    public async Task<Result<IDatabaseTransaction>> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(this.context))
        {
            return Result<IDatabaseTransaction>.Failure(ReentrantWriteError());
        }

        if (EntityFrameworkActiveEntityTransaction.RequiresDisposal(this.context) || this.context.Database.CurrentTransaction is not null)
        {
            return Result<IDatabaseTransaction>.Failure(new InvalidOperationError("A transaction cannot be started on this context."));
        }

        if (this.context.Database.CreateExecutionStrategy().RetriesOnFailure)
        {
            return Result<IDatabaseTransaction>.Failure(new InvalidOperationError("ActiveEntity transactions require an execution strategy without retries."));
        }

        try
        {
            this.ownedTransaction = await EntityFrameworkActiveEntityTransaction.BeginAsync(this.context, cancellationToken);
            return Result<IDatabaseTransaction>.Success(this.ownedTransaction);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<IDatabaseTransaction>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    /// <summary>
    /// Commits a database transaction.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result indicating success or failure.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var transactionResult = await provider.BeginTransactionAsync();
    /// if (transactionResult.IsSuccess) { await provider.CommitAsync(); }
    /// </code>
    /// </example>
    public async Task<Result> CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(this.context))
        {
            return Result.Failure(ReentrantWriteError());
        }

        var transaction = this.ownedTransaction;
        if (transaction is null || transaction != EntityFrameworkActiveEntityTransaction.Current(this.context))
        {
            return Result.Failure(new InvalidOperationError("There is no owned transaction to commit."));
        }

        try
        {
            if (EntityFrameworkActiveEntityTransaction.RequiresDisposal(this.context))
            {
                var rollback = await this.RollbackAsync();
                return Result.Merge(Result.Failure(new InvalidOperationError("Dispose the context after a failed write recovery.")), rollback);
            }

            var restore = this.CaptureWriteState(null);
            transaction.OnRolledBack(restore);
            await this.context.SaveChangesAsync(cancellationToken);
            var result = await transaction.CommitAsync(cancellationToken);
            if (result.HasError<ActiveEntityCommitOutcomeUnknownError>()) { EntityFrameworkActiveEntityTransaction.RequireDisposal(this.context); }

            return result;
        }
        catch (Exception ex)
        {
            var rollback = await this.RollbackAsync();
            return Result.Merge(Result.Failure(ex.GetFullMessage(), new ExceptionError(ex)), rollback);
        }
        finally
        {
            this.ownedTransaction = null;
        }
    }

    /// <summary>
    /// Rolls back a database transaction.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result indicating success or failure.</returns>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkProvider&lt;Customer, Guid, AppDbContext&gt;(context);
    /// var transactionResult = await provider.BeginTransactionAsync();
    /// if (transactionResult.IsSuccess) { await provider.RollbackAsync(); }
    /// </code>
    /// </example>
    public async Task<Result> RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(this.context))
        {
            return Result.Failure(ReentrantWriteError());
        }

        var transaction = this.ownedTransaction;
        if (transaction is null || transaction != EntityFrameworkActiveEntityTransaction.Current(this.context))
        {
            return Result.Failure(new InvalidOperationError("There is no owned transaction to roll back."));
        }

        try
        {
            await transaction.RollbackAsync();
            return Result.Success();
        }
        catch (Exception ex)
        {
            EntityFrameworkActiveEntityTransaction.RequireDisposal(this.context);
            return Result.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
        finally
        {
            this.ownedTransaction = null;
        }
    }

    private async Task<ResultPaged<TValue>> FindPageAsync<TValue>(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options,
        Func<IQueryable<TEntity>, CancellationToken, Task<List<TValue>>> readPage,
        CancellationToken cancellationToken)
    {
        var skip = Math.Max(0, options?.Skip ?? 0);
        var pageSize = options?.Take is > 0 ? options.Take.Value : 10;
        var page = (int)Math.Min((long)skip / pageSize + 1, int.MaxValue);
        var totalCount = 0L;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selection = this.BuildQuery(this.context.Set<TEntity>(), options, specifications, applyPaging: false);
            totalCount = await selection.LongCountAsync(cancellationToken).AnyContext();
            var query = skip > 0 ? selection.Skip(skip) : selection;
            var values = await readPage(query.Take(pageSize), cancellationToken).AnyContext();

            return ResultPaged<TValue>.Success(values, totalCount, page, pageSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return ResultPaged<TValue>.Success([], totalCount, page, pageSize)
                .WithError(new ExceptionError(ex))
                .WithMessage(ex.GetFullMessage());
        }
    }

    private void HandleInsert(TEntity entity)
    {
        if (entity is IConcurrency concurrency)
        {
            concurrency.ConcurrencyVersion = this.options.VersionGenerator();
        }

        this.context.Attach(entity);
        var root = this.context.Entry(entity);
        root.State = EntityState.Added;
        foreach (var owned in OwnedEntries(root))
        {
            owned.State = EntityState.Added;
        }
    }

    private static IEnumerable<EntityEntry> OwnedEntries(EntityEntry owner)
    {
        foreach (var navigation in owner.Navigations.Where(navigation => navigation.Metadata.TargetEntityType.IsOwned()))
        {
            var entries = navigation switch
            {
                ReferenceEntry { TargetEntry: { } reference } => new[] { reference },
                CollectionEntry { CurrentValue: { } values } collection => values.Cast<object>().Select(collection.FindEntry),
                _ => []
            };
            foreach (var entry in entries.Where(entry => entry is not null))
            {
                yield return entry;
                foreach (var descendant in OwnedEntries(entry))
                {
                    yield return descendant;
                }
            }
        }
    }

    private async Task<(Result<TEntity> Stored, bool HasOriginalValues)> HandleUpdateAsync(
        TEntity entity, WriteIntent intent, bool restoring, CancellationToken cancellationToken)
    {
        var tracked = this.WithoutFullChangeDetection(() => this.context.ChangeTracker.Entries<TEntity>()
            .FirstOrDefault(entry => Equals(entry.Entity.Id, entity.Id)));
        if (tracked is not null && !ReferenceEquals(tracked.Entity, entity) && this.options.MergeStrategy is null)
        {
            return (Result<TEntity>.Failure(new ConflictError("A different instance with the same identity is already tracked.")), false);
        }

        if (entity is IAuditable source)
        {
            var storedQuery = restoring ? this.context.Set<TEntity>() : this.VisibleEntities(forWrite: true);
            var stored = await this.ById(storedQuery.AsNoTracking(), entity.Id).FirstOrDefaultAsync(cancellationToken);
            if (stored is IAuditable { AuditState: { } audit })
            {
                if (source.AuditState is null)
                {
                    source.AuditState = audit;
                }
                else
                {
                    var current = source.AuditState;
                    if (intent == WriteIntent.Upsert && current.UpdatedDate == current.CreatedDate && current.UpdatedBy is null &&
                        current.CreatedBy is { } actor)
                    {
                        current.SetUpdated(actor, "Entity updated");
                    }

                    current.PreserveCreationFrom(audit);
                }
            }
        }

        var merged = this.options.MergeStrategy is null
            ? Result<TEntity>.Success(entity)
            : await this.options.MergeStrategy(this.context, entity, cancellationToken);
        if (merged.IsFailure)
        {
            return (merged, false);
        }

        if (merged.Value is not { } target)
        {
            return (Result<TEntity>.Failure(new InvalidOperationError("The merge strategy succeeded without returning an entity.")), false);
        }

        // A merge can materialize its own tracked target. Attaching a detached instance fabricates originals.
        var hasOriginalValues = ReferenceEquals(tracked?.Entity, target) ||
            (this.options.MergeStrategy is not null && this.WithoutFullChangeDetection(() => this.context.Entry(target).State != EntityState.Detached));
        if (!ReferenceEquals(tracked?.Entity, target))
        {
            this.context.Update(target);
        }

        this.ApplyConcurrency(target, entity);
        return (merged, hasOriginalValues);
    }

    private void ApplyConcurrency(TEntity target, TEntity caller)
    {
        if (target is not IConcurrency || caller is not IConcurrency original ||
            !this.options.EnableOptimisticConcurrency)
        {
            return;
        }

        var property = this.context.Entry(target).Property(nameof(IConcurrency.ConcurrencyVersion));
        if (property.Metadata.IsConcurrencyToken)
        {
            var originalVersion = original.ConcurrencyVersion;
            var newVersion = this.options.VersionGenerator();
            property.CurrentValue = newVersion;
            property.OriginalValue = originalVersion;
            property.IsModified = true;

            if (!ReferenceEquals(target, caller))
            {
                original.ConcurrencyVersion = newVersion;
            }
        }
    }

    private T WithoutFullChangeDetection<T>(Func<T> read)
    {
        var tracker = this.context.ChangeTracker;
        var enabled = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try { return read(); }
        finally { tracker.AutoDetectChangesEnabled = enabled; }
    }

    private (EntityEntry[] Entries, bool Scalar) GetSnapshotEntries(TEntity entity, bool preferScalarSnapshot)
    {
        var tracker = this.context.ChangeTracker;
        if (preferScalarSnapshot && tracker.AutoDetectChangesEnabled)
        {
            var entries = this.WithoutFullChangeDetection(() => tracker.Entries().ToArray());
            var root = entries.FirstOrDefault(entry => ReferenceEquals(entry.Entity, entity));
            if (root is { State: EntityState.Unchanged or EntityState.Modified }
                && entries.All(entry => (ReferenceEquals(entry.Entity, entity) || entry.State == EntityState.Unchanged)
                    && !entry.Metadata.GetForeignKeys().Any() && !entry.Metadata.GetReferencingForeignKeys().Any()
                    && !entry.Metadata.GetSkipNavigations().Any()))
            {
                // Only the operation-owned scalar needs detection before taking its rollback snapshot.
                // SaveChanges still detects unrelated pending changes before committing the scope.
                root.DetectChanges();
                return (entries, true);
            }
        }

        return (tracker.Entries().ToArray(), false);
    }

    private Action CaptureWriteState(TEntity entity, bool preferScalarSnapshot = false)
    {
        var id = entity?.Id;
        var version = (entity as IConcurrency)?.ConcurrencyVersion;
        var auditable = entity as IAuditable;
        var originalAudit = auditable?.AuditState;
        var auditSnapshot = originalAudit?.Copy();
        var (trackedEntries, scalarSnapshot) = this.GetSnapshotEntries(entity, preferScalarSnapshot);
        var operationEntries = new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (trackedEntries.FirstOrDefault(entry => ReferenceEquals(entry.Entity, entity)) is { } root)
        {
            operationEntries.Add(root.Entity);
            operationEntries.UnionWith(OwnedEntries(root).Select(entry => entry.Entity));
        }

        var entries = trackedEntries.ToDictionary(
            entry => entry.Entity,
            entry =>
            {
                var restoreOriginal = entry.State == EntityState.Modified && operationEntries.Contains(entry.Entity);
                return (State: restoreOriginal ? EntityState.Unchanged : entry.State,
                    Current: restoreOriginal ? entry.OriginalValues.Clone() : entry.CurrentValues.Clone(),
                    Original: entry.OriginalValues.Clone(),
                    Modified: entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).ToArray(),
                    Temporary: entry.Properties.Where(property => property.IsTemporary).Select(property => property.Metadata.Name).ToArray());
            }, ReferenceEqualityComparer.Instance);

        return () =>
        {
            try
            {
                var detectChanges = this.context.ChangeTracker.AutoDetectChangesEnabled;
                this.context.ChangeTracker.AutoDetectChangesEnabled = false;
                try
                {
                    foreach (var entry in this.context.ChangeTracker.Entries().ToArray())
                    {
                        if (!entries.ContainsKey(entry.Entity))
                        {
                            entry.State = EntityState.Detached;
                        }
                    }

                    foreach (var (tracked, snapshot) in entries)
                    {
                        var entry = this.context.Entry(tracked);
                        if (scalarSnapshot && snapshot.State == EntityState.Unchanged)
                        {
                            if (entry.State != EntityState.Unchanged)
                            {
                                entry.State = EntityState.Unchanged;
                            }

                            entry.OriginalValues.SetValues(snapshot.Original);
                            entry.CurrentValues.SetValues(snapshot.Current);
                            entry.DetectChanges();
                            continue;
                        }

                        if (entry.State == EntityState.Detached)
                        {
                            entry.State = snapshot.State;
                        }

                        entry.CurrentValues.SetValues(snapshot.Current);
                        entry.OriginalValues.SetValues(snapshot.Original);
                        if (entry.State != snapshot.State) { entry.State = snapshot.State; }

                        foreach (var name in snapshot.Temporary) { entry.Property(name).IsTemporary = true; }

                        if (snapshot.State == EntityState.Modified)
                        {
                            var modified = snapshot.Modified;
                            foreach (var property in entry.Properties)
                            {
                                property.IsModified = modified.Contains(property.Metadata.Name);
                            }
                        }
                    }

                    if (entity is not null && !entries.ContainsKey(entity))
                    {
                        entity.Id = id;
                        if (entity is IConcurrency concurrency && version is { } original)
                        {
                            concurrency.ConcurrencyVersion = original;
                        }
                    }

                    if (auditable is not null)
                    {
                        originalAudit?.RestoreFrom(auditSnapshot);
                        auditable.AuditState = originalAudit;
                    }
                }
                finally
                {
                    this.context.ChangeTracker.AutoDetectChangesEnabled = detectChanges;
                }
            }
            catch (Exception ex) when (!ex.IsTransientException())
            {
                EntityFrameworkActiveEntityTransaction.RequireDisposal(this.context);
                this.Logger.LogError("ActiveEntity could not restore the EF change tracker ({ErrorType}). Dispose the context.", ex.GetType().Name);
            }
        };
    }

    private IQueryable<TEntity> VisibleEntities(bool forWrite = false) => this.FilterDeleted(this.context.Set<TEntity>(), forWrite);

    private IQueryable<TEntity> FilterDeleted(IQueryable<TEntity> query, bool forWrite = false)
    {
        var policy = this.DeletionPolicy;
        if (policy.SoftDeleteEnabled && (policy.ExcludeDeleted || forWrite))
        {
            if (policy.Kind == ActiveEntityDeletionKind.AuditState)
            {
                return query.Where(entity => EF.Property<AuditState>(entity, nameof(IAuditable.AuditState)).Deleted != true);
            }

            return query.Where(entity => EF.Property<bool?>(entity, nameof(ISoftDeletable.Deleted)) != true);
        }

        return query;
    }

    private IQueryable<TEntity> ById(IQueryable<TEntity> query, object id)
    {
        var key = (TId)this.ConvertEntityId(id);
        var property = this.context.Model.FindEntityType(typeof(TEntity)).FindPrimaryKey().Properties.Single();
        var parameter = Expression.Parameter(typeof(TEntity), "entity");
        Expression<Func<TId>> capturedKey = () => key;
        return query.Where(Expression.Lambda<Func<TEntity, bool>>(
            Expression.Equal(Expression.Property(parameter, property.Name), capturedKey.Body), parameter));
    }

    private bool IsDefaultId(object id)
    {
        if (id is null)
        {
            return true;
        }

        var idType = id.GetType();
        return idType switch
        {
            { } t when t == typeof(Guid) => (Guid)id == Guid.Empty,
            { } t when t == typeof(int) => (int)id == 0,
            { } t when t == typeof(long) => (long)id == 0,
            { } t when t == typeof(string) => string.IsNullOrEmpty((string)id),
            { } t when typeof(EntityId<Guid>).IsAssignableFrom(t) => ((EntityId<Guid>)id).Value == Guid.Empty,
            { } t when typeof(EntityId<int>).IsAssignableFrom(t) => ((EntityId<int>)id).Value == 0,
            { } t when typeof(EntityId<long>).IsAssignableFrom(t) => ((EntityId<long>)id).Value == 0,
            { } t when typeof(EntityId<string>).IsAssignableFrom(t) => string.IsNullOrEmpty(((EntityId<string>)id).Value),
            _ => Equals(id, Activator.CreateInstance(idType))
        };
    }

    private object ConvertEntityId(object value)
    {
        if (typeof(TEntity).GetPropertyUnambiguous("Id")?.PropertyType == typeof(Guid) && value?.GetType() == typeof(string))
        {
            return Guid.Parse(value.ToString());
        }

        if (typeof(TEntity).GetPropertyUnambiguous("Id")?.PropertyType == typeof(int) && value?.GetType() == typeof(string))
        {
            return int.Parse(value.ToString());
        }

        if (typeof(TEntity).GetPropertyUnambiguous("Id")?.PropertyType == typeof(long) && value?.GetType() == typeof(string))
        {
            return long.Parse(value.ToString());
        }

        return value;
    }

    private IQueryable<TEntity> BuildQuery(
        IQueryable<TEntity> query,
        IFindOptions<TEntity> options,
        IEnumerable<ISpecification<TEntity>> specifications = null,
        bool applyPaging = true)
    {
        query = this.FilterDeleted(query);
        if (specifications != null)
        {
            foreach (var specification in specifications.SafeNull())
            {
                query = query.Where(specification.ToExpression());
            }
        }

        if (options?.NoTracking == true)
        {
            query = query.AsNoTracking();
        }

        if (options?.Distinct?.Expression is { } distinctExpression)
        {
            query = this.SelectDistinctRows(query, distinctExpression);
        }
        else if (options?.Distinct != null)
        {
            query = query.Distinct();
        }

        foreach (var include in (options?.Includes ?? []).Insert(options?.Include))
        {
            query = include.Path is null ? query.Include(include.Expression) : query.Include(include.Path);
        }

        IOrderedQueryable<TEntity> orderedQuery = null;
        foreach (var order in (options?.Orders ?? []).Insert(options?.Order))
        {
            orderedQuery = orderedQuery is null
                ? order.Direction == OrderDirection.Ascending
                    ? query.OrderBy(order.Expression)
                    : query.OrderByDescending(order.Expression)
                : order.Direction == OrderDirection.Ascending
                    ? orderedQuery.ThenBy(order.Expression)
                    : orderedQuery.ThenByDescending(order.Expression);
        }

        // Apply stable ordering to the complete selection before choosing a page.
        query = orderedQuery ?? query;
        if (!applyPaging)
        {
            return query;
        }

        if (options?.Skip.HasValue == true && options.Skip.Value > 0)
        {
            query = query.Skip(options.Skip.Value);
        }

        if (options?.Take.HasValue == true && options.Take.Value > 0)
        {
            query = query.Take(options.Take.Value);
        }

        return query;
    }

    private IQueryable<TEntity> SelectDistinctRows(
        IQueryable<TEntity> query,
        Expression<Func<TEntity, object>> groupingKey)
    {
        if (this.context.Model.FindEntityType(typeof(TEntity))?.FindPrimaryKey()?.Properties is [var primaryKey])
        {
            // EF Core 10 can fail when composing a query over a grouped entity projection.
            // Select one scalar primary key per group so the outer entity query stays composable.
            var keyName = primaryKey.Name;
            if (this.context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            {
                var sqliteKeys = query.GroupBy(groupingKey)
                    .Select(group => group.Min(entity => EF.Property<object>(entity, keyName)));
                return query.Where(entity => sqliteKeys.Contains(EF.Property<object>(entity, keyName)));
            }

            var selectedKeys = query.GroupBy(groupingKey).Select(group => group
                .OrderBy(entity => EF.Property<TId>(entity, keyName))
                .Select(entity => EF.Property<TId>(entity, keyName)).FirstOrDefault());
            return query.Where(entity => selectedKeys.Contains(EF.Property<TId>(entity, keyName)));
        }

        return query.GroupBy(groupingKey).Select(group => group.FirstOrDefault());
    }

    /// <summary>
    /// Represents typed logger.
    /// </summary>
    public static partial class TypedLogger
    {
        /// <summary>
        /// Writes a log entry for the upsert operation.
        /// </summary>
        /// <param name="logger">The logger that receives diagnostic events.</param>
        /// <param name="logKey">The structured logging key.</param>
        /// <param name="entityUpsertType">The entity upsert type used by the operation.</param>
        /// <param name="dbContextType">The db context type used by the operation.</param>
        /// <param name="dbContextId">The db context id used by the operation.</param>
        /// <param name="entityType">The name of the entity type.</param>
        /// <param name="entityId">The entity identifier.</param>
        /// <param name="entityTracked">The entity tracked used by the operation.</param>
        [LoggerMessage(0, LogLevel.Debug, "[{LogKey}] active entity: upsert - {EntityUpsertType} (context={DbContextType}/{DbContextId}, type={EntityType}, id={EntityId}, tracked={EntityTracked})")]
        public static partial void LogUpsert(ILogger logger, string logKey, string entityUpsertType, string dbContextType, string dbContextId, string entityType, object entityId, bool entityTracked);

        /// <summary>
        /// Writes a log entry for the delete operation.
        /// </summary>
        /// <param name="logger">The logger that receives diagnostic events.</param>
        /// <param name="logKey">The structured logging key.</param>
        /// <param name="dbContextType">The db context type used by the operation.</param>
        /// <param name="dbContextId">The db context id used by the operation.</param>
        /// <param name="entityType">The name of the entity type.</param>
        /// <param name="entityId">The entity identifier.</param>
        [LoggerMessage(1, LogLevel.Debug, "[{LogKey}] active entity: delete (context={DbContextType}/{DbContextId}, type={EntityType}, id={EntityId})")]
        public static partial void LogDelete(ILogger logger, string logKey, string dbContextType, string dbContextId, string entityType, object entityId);

        /// <summary>
        /// Writes a log entry for the entity state operation.
        /// </summary>
        /// <param name="logger">The logger that receives diagnostic events.</param>
        /// <param name="logKey">The structured logging key.</param>
        /// <param name="entityType">The name of the entity type.</param>
        /// <param name="entityKeySet">The entity key set used by the operation.</param>
        /// <param name="entityEntryState">The entity entry state used by the operation.</param>
        [LoggerMessage(2, LogLevel.Trace, "[{LogKey}] dbcontext entity state: {EntityType} (keySet={EntityKeySet}) -> {EntityEntryState}")]
        public static partial void LogEntityState(ILogger logger, string logKey, string entityType, bool entityKeySet, EntityState entityEntryState);
    }
}
