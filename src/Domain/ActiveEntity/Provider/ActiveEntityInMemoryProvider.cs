// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.Extensions.Logging;

/// <summary>
/// In-memory implementation of IEntityProvider for testing purposes.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TId">The type of the entity's identifier.</typeparam>
/// <example><code>configuration.For&lt;Customer, Guid&gt;().UseInMemoryProvider();</code></example>
public class ActiveEntityInMemoryProvider<TEntity, TId> : IActiveEntityEntityProvider<TEntity, TId>
    where TEntity : class, IEntity
{
    private readonly ILoggerFactory loggerFactory;
    private readonly ActiveEntityInMemoryProviderOptions<TEntity> options;
    private readonly InMemoryContext<TEntity> context;
    private readonly ActiveEntityInMemorySession session;

    private ActiveEntityDeletionPolicy DeletionPolicy => ActiveEntityDeletionScope.GetPolicy(this);

    /// <inheritdoc />
    public bool SupportsWriteBehaviorCallbacks => true;

    private InMemoryContext<TEntity> CurrentContext => this.session.GetContext(this.context);

    private enum WriteIntent { Insert, Update, Upsert }

    /// <inheritdoc />
    public object TransactionIdentity => ActiveEntityContextScope.GetTransactionIdentity(this.session);

    /// <summary>
    /// Initializes a new instance of the InMemoryProvider class.
    /// </summary>
    /// <param name="loggerFactory">The logger.</param>
    /// <param name="options">Configuration options for the in-memory provider.</param>
    /// <example><code>var provider = new ActiveEntityInMemoryProvider&lt;Customer, Guid&gt;(loggerFactory, options);</code></example>
    public ActiveEntityInMemoryProvider(ILoggerFactory loggerFactory, ActiveEntityInMemoryProviderOptions<TEntity> options = null)
        : this(loggerFactory, options, new ActiveEntityInMemorySession()) { }

    /// <summary>Creates a provider that participates in the in-memory transaction of the supplied scope.</summary>
    /// <example><code>var provider = new ActiveEntityInMemoryProvider&lt;Customer, Guid&gt;(loggerFactory, options, session);</code></example>
    public ActiveEntityInMemoryProvider(ILoggerFactory loggerFactory, ActiveEntityInMemoryProviderOptions<TEntity> options, ActiveEntityInMemorySession session)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(session);
        this.loggerFactory = loggerFactory;
        this.options = options;
        this.context = options.Context ?? new InMemoryContext<TEntity>();
        this.session = session;
    }

    /// <summary>
    /// Initializes a new instance of the InMemoryProvider class using a builder.
    /// </summary>
    /// <param name="loggerFactory">The logger factory used by the provider.</param>
    /// <param name="optionsBuilder">The builder for configuration options.</param>
    public ActiveEntityInMemoryProvider(ILoggerFactory loggerFactory, Builder<ActiveEntityInMemoryProviderOptionsBuilder<TEntity>, ActiveEntityInMemoryProviderOptions<TEntity>> optionsBuilder)
        : this(loggerFactory, optionsBuilder(new ActiveEntityInMemoryProviderOptionsBuilder<TEntity>()).Build()) { }

    /// <summary>
    /// Inserts an entity into the in-memory store.
    /// </summary>
    /// <param name="entity">The entity to insert.</param>
    /// <param name="callbacks">Optional callbacks invoked around the insert and delegated upsert operations.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the inserted entity.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var customer = new Customer { FirstName = "John" };
    /// var result = await provider.InsertAsync(customer);
    /// if (result.IsSuccess) { Console.WriteLine($"Inserted customer with ID: {result.Value.Id}"); }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> InsertAsync(
        TEntity entity,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
        CancellationToken cancellationToken = default)
    {
        if (entity == null)
        {
            return Result.Failure("Entity cannot be null.");
        }

        var result = await this.WriteAsync(entity, callbacks, WriteIntent.Insert, cancellationToken).AnyContext();

        return result.IsSuccess
            ? Result<TEntity>.Success(result.Value.entity)
            : Result<TEntity>.Failure().WithErrors(result.Errors);
    }

    /// <summary>
    /// Updates an existing entity in the in-memory store.
    /// </summary>
    /// <param name="entity">The entity to update.</param>
    /// <param name="callbacks">Optional callbacks invoked around the update and delegated upsert operations.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the updated entity.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var customer = await provider.FindOneAsync(customerId);
    /// customer.Value.FirstName = "Jane";
    /// var result = await provider.UpdateAsync(customer.Value);
    /// if (result.IsSuccess) { Console.WriteLine("Customer updated"); }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> UpdateAsync(
        TEntity entity,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
        CancellationToken cancellationToken = default)
    {
        var result = await this.WriteAsync(entity, callbacks, WriteIntent.Update, cancellationToken).AnyContext();

        return result.IsSuccess
            ? Result<TEntity>.Success(result.Value.entity)
            : Result<TEntity>.Failure().WithErrors(result.Errors);
    }

    /// <summary>
    /// Updates entities matching the given specification by setting the specified properties.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="set">A builder action to specify which properties to update and their values.</param>
    /// <param name="options">Optional find options (not used in in-memory provider).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the number of affected rows.</returns>
    /// <example>
    /// <code>
    /// var result = await provider.UpdateAsync(
    ///     new Specification&lt;User&gt;(u => u.IsDeleted),
    ///     set => set.Set(u => u.Status, "Archived"));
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
    /// <param name="options">Optional find options (not used in in-memory provider).</param>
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
        CancellationToken cancellationToken = default)
    {
        if (set == null)
        {
            return Task.FromResult(Result<long>.Failure("Update set cannot be null."));
        }

        var updateBuilder = new EntityUpdateSet<TEntity>();
        return this.MutateSetAsync(specifications, options, snapshot =>
        {
            set(updateBuilder);
            if (this.DeletionPolicy.SoftDeleteEnabled &&
                (updateBuilder.AssignsProperty(nameof(ISoftDeletable.Deleted)) || updateBuilder.AssignsProperty(nameof(IAuditable.AuditState))))
            {
                return Result.Failure(new InvalidOperationError("Set updates cannot change deletion state. Use an explicit entity update."));
            }

            if (updateBuilder.AssignsProperty(nameof(IEntity.Id)))
            {
                return Result.Failure(new InvalidInputError("Set updates cannot change entity identities."));
            }

            foreach (var entity in snapshot.Selection)
            {
                var id = entity.Id;
                updateBuilder.Apply(entity);
                if (!Equals(entity.Id, id))
                {
                    return Result.Failure(new InvalidInputError("Set updates cannot change entity identities."));
                }

                if (entity is IConcurrency versioned)
                {
                    versioned.ConcurrencyVersion = GuidGenerator.CreateSequential();
                }

                if (!snapshot.Context.TryUpdate(entity))
                {
                    return Result.Failure(new ConcurrencyError());
                }
            }

            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>
    /// Upserts an entity in the in-memory store (inserts if new, updates if exists).
    /// </summary>
    /// <param name="entity">The entity to upsert.</param>
    /// <param name="callbacks">Optional callbacks invoked before and after the applicable upsert, insert, or update stages.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the entity and the action performed.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var customer = new Customer { Id = Guid.NewGuid(), FirstName = "John" };
    /// var result = await provider.UpsertAsync(customer);
    /// Console.WriteLine($"Action: {result.Value.action}"); // Inserted or Updated
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result<(TEntity entity, RepositoryActionResult action)>> UpsertAsync(
        TEntity entity, ActiveEntityCallbackOptions<TEntity, TId> callbacks = null, CancellationToken cancellationToken = default) =>
        this.WriteAsync(entity, callbacks, WriteIntent.Upsert, cancellationToken);

    private async Task<Result<(TEntity entity, RepositoryActionResult action)>> WriteAsync(
        TEntity entity, ActiveEntityCallbackOptions<TEntity, TId> callbacks, WriteIntent intent, CancellationToken cancellationToken)
    {
        if (entity is null)
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure("Entity cannot be null.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var operation = this.session.EnterWrite();
        var context = this.CurrentContext;
        var idGenerator = this.options.IdGenerator ?? new InMemoryEntityIdGenerator<TEntity>(context);
        var id = entity.Id;
        var unset = idGenerator.IsNew(id);
        TEntity existing = null;
        if (!unset) { context.TryGet(id, out existing); }

        var isNew = existing is null;
        if (!isNew && intent == WriteIntent.Insert)
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure(new ConflictError("The entity already exists."));
        }

        var restoring = intent == WriteIntent.Update && this.DeletionPolicy.GetDeletedState(entity) == false;
        if (isNew && intent == WriteIntent.Update || this.IsDeleted(existing) && !restoring)
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure(new NotFoundError("The entity was not found."));
        }

        if (this.IsStale(existing, entity))
        {
            return Result<(TEntity, RepositoryActionResult)>.Failure(new ConcurrencyError());
        }

        var concurrency = entity as IConcurrency;
        var originalVersion = concurrency?.ConcurrencyVersion;
        var audited = entity as IAuditable;
        var originalAudit = audited?.AuditState;
        var auditSnapshot = originalAudit?.Copy();
        void Restore()
        {
            RestoreIdentity(entity, id, originalVersion);
            if (audited is not null)
            {
                originalAudit?.RestoreFrom(auditSnapshot);
                audited.AuditState = originalAudit;
            }
        }

        var policy = this.DeletionPolicy;
        var saved = false;
        try
        {
            var beforeWrite = await this.InvokeCallbackAsync(callbacks?.BeforeWriteAsync, cancellationToken);
            if (beforeWrite.IsFailure) return Result<(TEntity, RepositoryActionResult)>.Failure(beforeWrite);
            var result = await this.InvokeCallbackAsync(callbacks?.BeforeUpsertAsync, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure(result); }

            result = await this.InvokeCallbackAsync(isNew ? callbacks?.BeforeInsertAsync : callbacks?.BeforeUpdateAsync, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure(result); }

            if (unset) { idGenerator.SetNew(entity); }

            if (concurrency is not null) { concurrency.ConcurrencyVersion = GuidGenerator.CreateSequential(); }

            if (existing is IAuditable { AuditState: { } audit } && entity is IAuditable target)
            {
                if (target.AuditState is null)
                {
                    target.AuditState = audit.Clone();
                }
                else
                {
                    var current = target.AuditState;
                    if (intent == WriteIntent.Upsert && current.UpdatedDate == current.CreatedDate && current.UpdatedBy is null &&
                        current.CreatedBy is { } actor)
                    {
                        current.SetUpdated(actor, "Entity updated");
                    }

                    current.PreserveCreationFrom(audit);
                }
            }

            var staged = entity.Clone();
            result = await this.InvokeCallbackAsync(isNew ? callbacks?.AfterInsertAsync : callbacks?.AfterUpdateAsync, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure(result); }

            result = await this.InvokeCallbackAsync(callbacks?.AfterUpsertAsync, cancellationToken);
            if (result.IsFailure) { return Result<(TEntity, RepositoryActionResult)>.Failure(result); }

            cancellationToken.ThrowIfCancellationRequested();
            lock (context.GetGate())
            {
                context.TryGet(entity.Id, out var current);
                if (!ReferenceEquals(current, existing))
                {
                    return Result<(TEntity, RepositoryActionResult)>.Failure(isNew ? new ConflictError() : new ConcurrencyError());
                }

                saved = isNew ? context.TryAdd(staged) : context.TryUpdate(staged);
            }

            if (saved)
            {
                this.session.OnRollback(Restore);
            }

            return saved
                ? Result<(TEntity entity, RepositoryActionResult action)>.Success((entity, isNew ? RepositoryActionResult.Inserted : RepositoryActionResult.Updated))
                : Result<(TEntity entity, RepositoryActionResult action)>.Failure(new ConflictError());
        }
        finally
        {
            if (!saved)
            {
                Restore();
            }
        }
    }

    private static void RestoreIdentity(TEntity entity, object id, Guid? version)
    {
        entity.Id = id;
        if (entity is IConcurrency concurrency && version is { } original)
        {
            concurrency.ConcurrencyVersion = original;
        }
    }

    private bool IsStale(TEntity stored, TEntity caller) =>
        this.options.EnableOptimisticConcurrency && stored is IConcurrency previous && caller is IConcurrency current &&
        !previous.ConcurrencyVersion.IsEmpty() && previous.ConcurrencyVersion != current.ConcurrencyVersion;

    private bool IsDeleted(TEntity entity) => this.DeletionPolicy.IsDeleted(entity);

    private bool IsHidden(TEntity entity) => this.DeletionPolicy.ExcludeDeleted && this.IsDeleted(entity);

    private IEnumerable<TEntity> VisibleEntities() => this.CurrentContext.Entities.Where(entity => !this.IsHidden(entity)).Select(entity => entity.Clone());

    private Task<Result> InvokeCallbackAsync(
        Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> callback, CancellationToken cancellationToken) =>
        callback?.Invoke(this, cancellationToken) ?? Task.FromResult(Result.Success());

    /// <summary>
    /// Deletes an entity from the in-memory store.
    /// </summary>
    /// <param name="entity">The entity to delete.</param>
    /// <param name="callbacks">Optional callbacks invoked before and after deletion.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result indicating success or failure.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var customer = await provider.FindOneAsync(customerId);
    /// var result = await provider.DeleteAsync(customer.Value);
    /// if (result.IsSuccess) { Console.WriteLine("Customer deleted"); }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result> DeleteAsync(
        TEntity entity,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
        CancellationToken cancellationToken = default)
    {
        if (entity?.Id is null) return Result.Failure(new NotFoundError());
        var configured = this.DeletionPolicy.ValidateDeletion(entity);
        if (configured.IsFailure) return configured;
        using var operation = this.session.EnterWrite();
        var context = this.CurrentContext;
        if (!context.TryGet(entity.Id, out var stored) || this.IsDeleted(stored))
        {
            return Result.Failure(new NotFoundError("The entity was not found."));
        }

        if (this.IsStale(stored, entity)) return Result.Failure(new ConcurrencyError());
        var audited = entity as IAuditable;
        var originalAudit = audited?.AuditState;
        var auditSnapshot = originalAudit?.Copy();
        void Restore()
        {
            if (audited is not null)
            {
                originalAudit?.RestoreFrom(auditSnapshot);
                audited.AuditState = originalAudit;
            }
        }

        var policy = this.DeletionPolicy;
        var saved = false;
        try
        {
            var beforeWrite = await this.InvokeCallbackAsync(callbacks?.BeforeWriteAsync, cancellationToken);
            if (beforeWrite.IsFailure) return beforeWrite;
            var result = await this.InvokeCallbackAsync(callbacks?.BeforeDeleteAsync, cancellationToken);
            if (result.IsFailure) return result;

            TEntity staged = null;
            if (this.DeletionPolicy.SoftDeleteEnabled)
            {
                staged = stored.Clone();
                result = this.DeletionPolicy.MarkDeleted(staged);
                if (result.IsFailure) return result;
                if (staged is IConcurrency concurrency) concurrency.ConcurrencyVersion = GuidGenerator.CreateSequential();
            }

            result = await this.InvokeCallbackAsync(callbacks?.AfterDeleteAsync, cancellationToken);
            if (result.IsFailure) return result;
            cancellationToken.ThrowIfCancellationRequested();
            lock (context.GetGate())
            {
                context.TryGet(entity.Id, out var current);
                if (!ReferenceEquals(current, stored)) return Result.Failure(new ConcurrencyError());
                saved = staged is null ? context.TryRemove(entity.Id, out _) : context.TryUpdate(staged);
            }

            if (!saved) return Result.Failure(new ConflictError());
            this.session.OnRollback(Restore);
            if (staged is not null)
            {
                this.session.OnCommitted(() =>
                {
                    if (policy.Kind == ActiveEntityDeletionKind.DeletedFlag) ((ISoftDeletable)entity).SetDeleted();
                    if (entity is IConcurrency targetVersion && staged is IConcurrency storedVersion)
                    {
                        targetVersion.ConcurrencyVersion = storedVersion.ConcurrencyVersion;
                    }
                });
            }

            return Result.Merge(Result.Success(), beforeWrite);
        }
        finally
        {
            if (!saved) Restore();
        }
    }

    ///// <summary>
    ///// Deletes an entity by its ID from the in-memory store.
    ///// </summary>
    ///// <param name="id">The ID of the entity to delete.</param>
    ///// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    ///// <returns>A task with a Result containing the action performed (Deleted/None/NotFound).</returns>
    ///// <example>
    ///// <code>
    ///// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    ///// var result = await provider.DeleteAsync(customerId);
    ///// if (result.IsSuccess && result.Value == RepositoryActionResult.Deleted) { Console.WriteLine("Customer deleted"); }
    ///// </code>
    ///// </example>
    //public async Task<Result<RepositoryActionResult>> DeleteAsync(
    //    object id,
    //    ActiveEntityCallbackOptions<TEntity, TId> callbacks = null,
    //    CancellationToken cancellationToken = default)
    //{
    //    if (id == null)
    //    {
    //        return await Task.FromResult(Result<RepositoryActionResult>.Failure("Id cannot be null."));//.WithValue(RepositoryActionResult.None);
    //    }

    //    this.@lock.EnterWriteLock();
    //    try
    //    {
    //        if (callbacks?.BeforeDeleteAsync != null)
    //        {
    //            var cbResult = await callbacks.BeforeDeleteAsync(cancellationToken).AnyContext();
    //            if (cbResult.IsFailure) return Result.Failure().WithErrors(cbResult.Errors);
    //        }

    //        var result = await (this.context.TryRemove(id, out _)
    //            ? Task.FromResult(Result<RepositoryActionResult>.Success(RepositoryActionResult.Deleted))
    //            : Task.FromResult(Result<RepositoryActionResult>.Success(RepositoryActionResult.NotFound)));

    //        if (callbacks?.AfterDeleteAsync != null)
    //        {
    //            var cbResult = await callbacks.AfterDeleteAsync(cancellationToken).AnyContext();
    //            if (cbResult.IsFailure) return Result.Failure().WithErrors(cbResult.Errors);
    //        }

    //        return result;
    //    }
    //    finally
    //    {
    //        this.@lock.ExitWriteLock();
    //    }
    //}

    /// <summary>
    /// Deletes entities matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (not used in in-memory provider).</param>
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
    /// <param name="options">Optional find options (not used in in-memory provider).</param>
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
    public Task<Result<long>> DeleteSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        if (this.DeletionPolicy.SoftDeleteEnabled ||
            this.DeletionPolicy.Kind == ActiveEntityDeletionKind.Unconfigured &&
            (typeof(IAuditable).IsAssignableFrom(typeof(TEntity)) || typeof(ISoftDeletable).IsAssignableFrom(typeof(TEntity))))
        {
            return Task.FromResult(Result<long>.Failure(new InvalidOperationError("Set deletion requires an explicitly configured physical-delete policy.")));
        }

        return this.MutateSetAsync(specifications, options, snapshot =>
        {
            foreach (var entity in snapshot.Selection)
            {
                snapshot.Context.TryRemove(entity.Id, out _);
            }

            return Result.Success();
        }, cancellationToken);
    }

    private Task<Result<long>> MutateSetAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options,
        Func<(InMemoryContext<TEntity> Context, List<TEntity> Selection), Result> mutate, CancellationToken cancellationToken)
    {
        using var operation = this.session.EnterWrite();
        var context = this.CurrentContext;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            InMemoryContext<TEntity> snapshot;
            long revision;
            lock (context.GetGate())
            {
                revision = context.GetRevision();
                snapshot = context.CreateSnapshot();
            }

            var matches = snapshot.Entities.Where(entity => !this.IsHidden(entity)).Select(entity => entity.Clone());
            foreach (var specification in specifications.SafeNull())
            {
                matches = matches.Where(specification.ToPredicate());
            }

            var selection = this.FindAll(matches, options, cancellationToken).ToList();
            var result = mutate((snapshot, selection));
            if (result.IsFailure)
            {
                return Task.FromResult(Result<long>.Failure(result));
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (context.GetGate())
            {
                if (context.GetRevision() != revision)
                {
                    return Task.FromResult(Result<long>.Failure(new ConcurrencyError()));
                }

                if (selection.Count > 0)
                {
                    context.Publish(snapshot);
                }
            }

            return Task.FromResult(Result<long>.Success(selection.Count));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(Result<long>.Failure(ex.GetFullMessage(), new ExceptionError(ex)));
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var result = await provider.FindOneAsync(customerId);
    /// if (result.IsSuccess && result.Value != null) { Console.WriteLine(result.Value.FirstName); }
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result<TEntity>> FindOneAsync(object id, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (NormalizeLookupId(id) is not { } key)
        {
            return Task.FromResult(Result<TEntity>.Failure(new InvalidInputError("The entity ID is invalid.")));
        }

        this.CurrentContext.TryGet(key, out var entity);

        return Task.FromResult(Result<TEntity>.SuccessIf(entity != null && !this.IsHidden(entity), entity?.Clone(), new NotFoundError()));
    }

    private static object NormalizeLookupId(object id) => id switch
    {
        TId => id,
        string value when typeof(TId) == typeof(Guid) && Guid.TryParse(value, out var key) => key,
        string value when typeof(TId) == typeof(int) && int.TryParse(value, out var key) => key,
        string value when typeof(TId) == typeof(long) && long.TryParse(value, out var key) => key,
        _ => null
    };

    /// <summary>
    /// Finds a single entity matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter the entity.</param>
    /// <param name="options">Optional find options (e.g., includes, no-tracking).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the found entity or null.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.FindOneAsync(spec);
    /// if (result.IsSuccess && result.Value != null) { Console.WriteLine(result.Value.FirstName); }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> FindOneAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entity = (await this.FindAllAsync([specification], options, cancellationToken).AnyContext()).Value.FirstOrDefault();

        return Result<TEntity>.SuccessIf(entity != null && !this.IsHidden(entity), entity?.Clone(), new NotFoundError());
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.FindOneAsync(specs);
    /// if (result.IsSuccess && result.Value != null) { Console.WriteLine(result.Value.FirstName); }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<TEntity>> FindOneAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entity = (await this.FindAllAsync(specifications, options, cancellationToken).AnyContext()).Value.FirstOrDefault();

        return Result<TEntity>.SuccessIf(entity != null && !this.IsHidden(entity), entity?.Clone(), new NotFoundError());
    }

    /// <summary>
    /// Finds all entities matching the given options.
    /// </summary>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entities.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var options = new FindOptions<Customer> { Take = 10 };
    /// var result = await provider.FindAllAsync(options);
    /// if (result.IsSuccess) { foreach (var customer in result.Value) { Console.WriteLine(customer.FirstName); } }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.FindAllAsync(spec);
    /// if (result.IsSuccess) { foreach (var customer in result.Value) { Console.WriteLine(customer.FirstName); } }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.FindAllAsync(specs);
    /// if (result.IsSuccess) { foreach (var customer in result.Value) { Console.WriteLine(customer.FirstName); } }
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result<IEnumerable<TEntity>>> FindAllAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        //this.@lock.EnterReadLock();
        //try
        //{
        var entities = this.FindAll(this.FindMatches(specifications), options, cancellationToken).ToList();

        return Task.FromResult(Result<IEnumerable<TEntity>>.Success(entities));
        //}
        //finally
        //{
        //    this.@lock.ExitReadLock();
        //}
    }

    /// <summary>
    /// Finds all entities matching the given options with pagination.
    /// </summary>
    /// <param name="options">Optional find options (e.g., paging, ordering, includes).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged entities and total count.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var options = new FindOptions<Customer> { Skip = 10, Take = 5 };
    /// var result = await provider.FindAllPagedAsync(options);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.FindAllPagedAsync(spec);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.FindAllPagedAsync(specs);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// ]]>
    /// </code>
    /// </example>
    public Task<ResultPaged<TEntity>> FindAllPagedAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(this.FindPage(specifications, options, static entities => entities, cancellationToken));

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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var result = await provider.ProjectAllAsync(c => c.FirstName);
    /// if (result.IsSuccess) { foreach (var name in result.Value) { Console.WriteLine(name); } }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TProjection>>> ProjectAllAsync<TProjection>(Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entities = await this.FindAllAsync(options: options, cancellationToken).AnyContext();
        var compiledProjection = projection.Compile();
        var projected = entities.Value.Select(compiledProjection);

        return Result<IEnumerable<TProjection>>.Success(projected);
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.ProjectAllAsync(spec, c => c.FirstName);
    /// if (result.IsSuccess) { foreach (var name in result.Value) { Console.WriteLine(name); } }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TProjection>>> ProjectAllAsync<TProjection>(ISpecification<TEntity> specification, Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entities = await this.FindAllAsync(specification, options, cancellationToken).AnyContext();
        var compiledProjection = projection.Compile();
        var projected = entities.Value.Select(compiledProjection);

        return Result<IEnumerable<TProjection>>.Success(projected);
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.ProjectAllAsync(specs, c => c.FirstName);
    /// if (result.IsSuccess) { foreach (var name in result.Value) { Console.WriteLine(name); } }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TProjection>>> ProjectAllAsync<TProjection>(IEnumerable<ISpecification<TEntity>> specifications, Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entities = await this.FindAllAsync(specifications, options, cancellationToken).AnyContext();
        var compiledProjection = projection.Compile();
        var projected = entities.Value.Select(compiledProjection);

        return Result<IEnumerable<TProjection>>.Success(projected);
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var options = new FindOptions<Customer> { Skip = 10, Take = 5 };
    /// var result = await provider.ProjectAllPagedAsync(c => c.FirstName, options);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.ProjectAllPagedAsync(spec, c => c.FirstName);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.ProjectAllPagedAsync(specs, c => c.FirstName);
    /// if (result.IsSuccess) { Console.WriteLine($"Total: {result.Value.TotalCount}"); }
    /// ]]>
    /// </code>
    /// </example>
    public Task<ResultPaged<TProjection>> ProjectAllPagedAsync<TProjection>(IEnumerable<ISpecification<TEntity>> specifications, Expression<Func<TEntity, TProjection>> projection, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(this.FindPage(specifications, options, entities => entities.Select(projection.Compile()), cancellationToken));

    /// <summary>
    /// Checks if any entities exist matching the given options.
    /// </summary>
    /// <param name="id">The id.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing a boolean indicating if entities exist.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var result = await provider.ExistsAsync();
    /// if (result.IsSuccess && result.Value) { Console.WriteLine("Entities exist"); }
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result<bool>> ExistsAsync(object id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (NormalizeLookupId(id) is not { } key)
        {
            return Task.FromResult(Result<bool>.Failure(new InvalidInputError("The entity ID is invalid.")));
        }

        return Task.FromResult(Result<bool>.Success(this.CurrentContext.TryGet(key, out var entity) && !this.IsHidden(entity)));
    }

    /// <summary>
    /// Checks if any entities exist matching the given options.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing a boolean indicating if entities exist.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var result = await provider.ExistsAsync();
    /// if (result.IsSuccess && result.Value) { Console.WriteLine("Entities exist"); }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<bool>> ExistsAsync(CancellationToken cancellationToken = default)
    {
        var count = await this.CountAsync(cancellationToken: cancellationToken).AnyContext();

        return Result<bool>.Success(count.Value > 0);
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.ExistsAsync(spec);
    /// if (result.IsSuccess && result.Value) { Console.WriteLine("Matching entities exist"); }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<bool>> ExistsAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var count = await this.CountAsync(specification, cancellationToken: cancellationToken).AnyContext();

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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.ExistsAsync(specs);
    /// if (result.IsSuccess && result.Value) { Console.WriteLine("Matching entities exist"); }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<bool>> ExistsAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var count = await this.CountAsync(specifications: specifications, cancellationToken: cancellationToken).AnyContext();

        return Result<bool>.Success(count.Value > 0);
    }

    /// <summary>
    /// Counts entities matching the given options.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the count of entities.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var result = await provider.CountAsync();
    /// if (result.IsSuccess) { Console.WriteLine($"Total entities: {result.Value}"); }
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result<long>> CountAsync(CancellationToken cancellationToken = default)
    {
        //this.@lock.EnterReadLock();
        //try
        //{
        var result = this.VisibleEntities();
        result = this.FindAll(result, null, cancellationToken);

        return Task.FromResult(Result<long>.Success(result.Count()));
        //}
        //finally
        //{
        //    this.@lock.ExitReadLock();
        //}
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.CountAsync(spec);
    /// if (result.IsSuccess) { Console.WriteLine($"Matching entities: {result.Value}"); }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.CountAsync(specs);
    /// if (result.IsSuccess) { Console.WriteLine($"Matching entities: {result.Value}"); }
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result<long>> CountAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        //this.@lock.EnterReadLock();
        //try
        //{
        var result = this.FindAll(this.FindMatches(specifications), options, cancellationToken);

        return Task.FromResult(Result<long>.Success(result.Count()));
        //}
        //finally
        //{
        //    this.@lock.ExitReadLock();
        //}
    }

    /// <summary>
    /// Finds all entity IDs matching the given options.
    /// </summary>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entity IDs.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var result = await provider.FindAllIdsAsync();
    /// if (result.IsSuccess) { foreach (var id in result.Value) { Console.WriteLine(id); } }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TId>>> FindAllIdsAsync(IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entities = await this.FindAllAsync(options: options, cancellationToken).AnyContext();
        var ids = entities.Value.Select(e => (TId)e.Id);

        return Result<IEnumerable<TId>>.Success(ids);
    }

    /// <summary>
    /// Finds all entity IDs matching the given specification.
    /// </summary>
    /// <param name="specification">The specification to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entity IDs.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.FindAllIdsAsync(spec);
    /// if (result.IsSuccess) { foreach (var id in result.Value) { Console.WriteLine(id); } }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TId>>> FindAllIdsAsync(ISpecification<TEntity> specification, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entities = await this.FindAllAsync(specification, options, cancellationToken).AnyContext();
        var ids = entities.Value.Select(e => (TId)e.Id);

        return Result<IEnumerable<TId>>.Success(ids);
    }

    /// <summary>
    /// Finds all entity IDs matching the given specifications.
    /// </summary>
    /// <param name="specifications">The specifications to filter entities.</param>
    /// <param name="options">Optional find options (e.g., filtering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the collection of entity IDs.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.FindAllIdsAsync(specs);
    /// if (result.IsSuccess) { foreach (var id in result.Value) { Console.WriteLine(id); } }
    /// ]]>
    /// </code>
    /// </example>
    public async Task<Result<IEnumerable<TId>>> FindAllIdsAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
    {
        var entities = await this.FindAllAsync(specifications, options, cancellationToken).AnyContext();
        var ids = entities.Value.Select(e => (TId)e.Id);

        return Result<IEnumerable<TId>>.Success(ids);
    }

    /// <summary>
    /// Finds all entity IDs matching the given options with pagination.
    /// </summary>
    /// <param name="options">Optional find options (e.g., paging, ordering).</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a ResultPaged containing the paged entity IDs and total count.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var options = new FindOptions<Customer> { Skip = 10, Take = 5 };
    /// var result = await provider.FindAllIdsPagedAsync(options);
    /// if (result.IsSuccess) { Console.WriteLine($"Total IDs: {result.Value.TotalCount}"); }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var spec = new Specification<Customer>(c => c.LastName == "Doe");
    /// var result = await provider.FindAllIdsPagedAsync(spec);
    /// if (result.IsSuccess) { Console.WriteLine($"Total IDs: {result.Value.TotalCount}"); }
    /// ]]>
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
    /// <![CDATA[
    /// var provider = new InMemoryProvider<Customer, Guid>(loggerFactory, new InMemoryContext<Customer>());
    /// var specs = new[] { new Specification<Customer>(c => c.LastName == "Doe") };
    /// var result = await provider.FindAllIdsPagedAsync(specs);
    /// if (result.IsSuccess) { Console.WriteLine($"Total IDs: {result.Value.TotalCount}"); }
    /// ]]>
    /// </code>
    /// </example>
    public Task<ResultPaged<TId>> FindAllIdsPagedAsync(IEnumerable<ISpecification<TEntity>> specifications, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(this.FindPage(specifications, options, static entities => entities.Select(entity => (TId)entity.Id), cancellationToken));

    /// <summary>
    /// Begins a transaction in the in-memory store.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result containing the transaction object.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var result = await provider.BeginTransactionAsync();
    /// if (result.IsSuccess) { await provider.InsertAsync(customer); }
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result<IDatabaseTransaction>> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(this.session.Begin(this, this.context, cancellationToken));

    /// <summary>
    /// Commits a transaction in the in-memory store.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result indicating success or failure.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var result = await provider.CommitTransactionAsync();
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result> CommitTransactionAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(this.session.Complete(this, commit: true, cancellationToken));

    /// <summary>
    /// Rolls back a transaction in the in-memory store.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A task with a Result indicating success or failure.</returns>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// var result = await provider.RollbackAsync();
    /// ]]>
    /// </code>
    /// </example>
    public Task<Result> RollbackAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(this.session.Complete(this, commit: false, cancellationToken));

    private ResultPaged<TValue> FindPage<TValue>(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options,
        Func<IEnumerable<TEntity>, IEnumerable<TValue>> project,
        CancellationToken cancellationToken)
    {
        var skip = Math.Max(0, options?.Skip ?? 0);
        var pageSize = options?.Take is > 0 ? options.Take.Value : 10;
        var page = (int)Math.Min((long)skip / pageSize + 1, int.MaxValue);
        var totalCount = 0L;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selection = this.FindAll(this.FindMatches(specifications), options, cancellationToken, applyPaging: false).ToList();
            totalCount = selection.Count;
            var values = project(selection.Skip(skip).Take(pageSize)).ToList();
            cancellationToken.ThrowIfCancellationRequested();

            return ResultPaged<TValue>.Success(values, totalCount, page, pageSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return ResultPaged<TValue>.Success([], totalCount, page, pageSize)
                .WithError(new ExceptionError(ex))
                .WithMessage(ex.GetFullMessage());
        }
    }

    private IEnumerable<TEntity> FindMatches(IEnumerable<ISpecification<TEntity>> specifications)
    {
        var entities = this.VisibleEntities();
        foreach (var specification in specifications.SafeNull())
        {
            entities = entities.Where(specification.ToPredicate());
        }

        return entities;
    }

    private IEnumerable<TEntity> FindAll(
        IEnumerable<TEntity> entities,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default,
        bool applyPaging = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        //this.@lock.EnterReadLock();
        //try
        //{
        var result = entities;

        if (applyPaging && options?.Distinct?.Expression != null)
        {
            result = result.GroupBy(options.Distinct.Expression.Compile()).Select(g => g.FirstOrDefault());
        }

        if (options?.Distinct != null && options.Distinct.Expression == null)
        {
            result = result.Distinct();
        }
        else if (options?.Distinct != null && options.Distinct.Expression != null)
        {
            result = result.GroupBy(options.Distinct.Expression.Compile()).Select(g => g.FirstOrDefault());
        }

        IOrderedEnumerable<TEntity> orderedResult = null;
        foreach (var order in (options?.Orders ?? []).Insert(options?.Order))
        {
            var selector = order.Expression.Compile();
            object Key(TEntity entity) => selector(entity) switch
            {
                EntityId<Guid> id => id.Value,
                EntityId<int> id => id.Value,
                EntityId<long> id => id.Value,
                EntityId<string> id => id.Value,
                var value => value
            };

            orderedResult = orderedResult == null
                ? order.Direction == OrderDirection.Ascending
                    ? result.OrderBy(Key)
                    : result.OrderByDescending(Key)
                : order.Direction == OrderDirection.Ascending
                    ? orderedResult.ThenBy(Key)
                    : orderedResult.ThenByDescending(Key);
        }

        if (orderedResult != null)
        {
            result = orderedResult;
        }

        if (applyPaging && options?.Skip is > 0)
        {
            result = result.Skip(options.Skip.Value);
        }

        if (applyPaging && options?.Take is > 0)
        {
            result = result.Take(options.Take.Value);
        }

        return result;
        //}
        //finally
        //{
        //    this.@lock.ExitReadLock();
        //}
    }
}
