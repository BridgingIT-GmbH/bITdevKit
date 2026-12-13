// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// EntityFrameworkRepositoryWrapper is a repository implementation using Entity Framework Core.
/// It provides a wrapper around the generic repository to handle CRUD operations for a specific entity type.
/// </summary>
/// <typeparam name="TEntity">The type of the entity.</typeparam>
/// <typeparam name="TContext">The type of the DbContext.</typeparam>
/// <example><code>services.AddEntityFrameworkRepository&lt;Order, OrdersDbContext&gt;();</code></example>
public class EntityFrameworkRepositoryWrapper<TEntity, TContext>(ILoggerFactory loggerFactory, TContext context)
    : EntityFrameworkGenericRepository<TEntity>(loggerFactory, context)
    where TEntity : class, IEntity
    where TContext : DbContext
{
    internal EntityFrameworkRepositoryWrapper(ILoggerFactory loggerFactory, TContext context, GenericEntityMergeStrategy.Options mergeOptions)
        : this(loggerFactory, context)
    {
        this.Options.MergeOptions = mergeOptions;
    }
}

/// <summary>
/// EntityFrameworkGenericRepository is a generic repository for Entity Framework,
/// providing essential CRUD operations for entity types.
/// </summary>
/// <typeparam name="TEntity">The type of the entity.</typeparam>
/// <example><code>var repository = new EntityFrameworkGenericRepository&lt;Order&gt;(o => o.DbContext(db).GenericMergeStrategy());</code></example>
public partial class EntityFrameworkGenericRepository<TEntity>
    : // TODO: rename to EntityFrameworkRepository + Obsolete
        EntityFrameworkReadOnlyGenericRepository<TEntity>, IGenericRepository<TEntity>
    where TEntity : class, IEntity
{
    /// <summary>
    /// A generic repository class for Entity Framework, providing basic CRUD operations on entities.
    /// </summary>
    protected EntityFrameworkGenericRepository(EntityFrameworkRepositoryOptions options)
        : base(options) { }

    /// <summary>
    /// Specifies an Entity Framework repository to manage entities of type <typeparamref name="TEntity"/>.
    /// </summary>
    public EntityFrameworkGenericRepository(
        Builder<EntityFrameworkRepositoryOptionsBuilder, EntityFrameworkRepositoryOptions> optionsBuilder)
        : this(optionsBuilder(new EntityFrameworkRepositoryOptionsBuilder()).Build()) { }

    /// <summary>
    /// A generic repository for performing CRUD operations on an entity using Entity Framework.
    /// </summary>
    public EntityFrameworkGenericRepository(ILoggerFactory loggerFactory, DbContext context)
        : base(o => o.LoggerFactory(loggerFactory).DbContext(context)) { }

    /// <inheritdoc />
    public virtual async Task<long> UpdateSetAsync(
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        return await this.UpdateSetAsync([], set, options, cancellationToken).AnyContext();
    }

    /// <inheritdoc />
    public virtual async Task<long> UpdateSetAsync(
        ISpecification<TEntity> specification,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        return await this.UpdateSetAsync([specification], set, options, cancellationToken).AnyContext();
    }

    /// <inheritdoc />
    public virtual async Task<long> UpdateSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        EnsureArg.IsNotNull(set, nameof(set));

        var updateBuilder = new EntityFrameworkEntityUpdateSet<TEntity>();
        set(updateBuilder);

        var query = this.BuildSetQuery(specifications, options);

        var affected = await query.ExecuteUpdateAsync(
            setters => updateBuilder.ApplyTo(setters),
            cancellationToken).AnyContext();

        return affected;
    }

    /// <summary>
    /// Inserts the provided entity.
    /// </summary>
    /// <param name="entity">The entity to insert.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous insert operation. The task result contains the inserted entity.</returns>
    /// <example>
    /// <code>
    /// var entity = new YourEntity();
    /// var repository = new EntityFrameworkGenericRepository(context);
    /// var insertedEntity = await repository.InsertAsync(entity);
    /// </code>
    /// </example>
    public virtual async Task<TEntity> InsertAsync(TEntity entity, CancellationToken cancellationToken = default)
    {
        if (this.Options.MergeOptions is null)
        {
            var result = await this.UpsertAsync(entity, cancellationToken).AnyContext();
            return result.entity;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (entity is not null)
        {
            await this.StageInsertAsync(entity, cancellationToken).AnyContext();
            await this.SaveIfEnabledAsync(cancellationToken).AnyContext();
        }

        return entity;
    }

    /// <inheritdoc />
    public virtual async Task<IEnumerable<TEntity>> InsertSetAsync(
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
    {
        var items = entities.SafeNull().Where(e => e is not null).ToList();
        if (items.Count == 0)
        {
            return [];
        }

        foreach (var entity in items.OfType<IConcurrency>())
        {
            entity.ConcurrencyVersion = this.Options.VersionGenerator();
        }

        this.Options.DbContext.Set<TEntity>().AddRange(items);

        if (this.Options.Autosave)
        {
            foreach (var entry in this.Options.DbContext.ChangeTracker.Entries())
            {
                TypedLogger.LogEntityState(this.Logger, Constants.LogKey, entry.Entity.GetType().Name, entry.IsKeySet, entry.State);
            }

            await this.Options.DbContext.SaveChangesAsync(cancellationToken).AnyContext();
        }

        return items;
    }

    /// <summary>
    /// Updates an existing entity. A missing row fails with a result containing a <see cref="NotFoundError"/>.
    /// </summary>
    /// <param name="entity">The entity to update.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The updated entity.</returns>
    /// <example>
    /// var updatedEntity = await repository.UpdateAsync(entity);
    /// </example>
    public virtual async Task<TEntity> UpdateAsync(TEntity entity, CancellationToken cancellationToken = default)
    {
        var result = await this.WriteAsync(entity, allowInsert: false, cancellationToken).AnyContext();

        return result.entity;
    }

    /// <summary>
    /// Inserts or updates the provided entity. With generic merge enabled, only an unset generated key starts an insert.
    /// </summary>
    /// <param name="entity">The entity to insert or update.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>
    /// A tuple containing the entity and the result of the action (Inserted or Updated).
    /// </returns>
    public virtual Task<(TEntity entity, RepositoryActionResult action)> UpsertAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        this.WriteAsync(entity, allowInsert: true, cancellationToken);

    private async Task<(TEntity entity, RepositoryActionResult action)> WriteAsync(TEntity entity, bool allowInsert, CancellationToken cancellationToken)
    {
        var restore = this.CaptureWriteState(entity);
        try
        {
            return await this.WriteCoreAsync(entity, allowInsert, cancellationToken).AnyContext();
        }
        catch
        {
            restore();
            throw;
        }
    }

    private Action CaptureWriteState(TEntity entity)
    {
        var context = this.Options.DbContext;
        var id = entity?.Id;
        var version = (entity as IConcurrency)?.ConcurrencyVersion;
        var entries = context.ChangeTracker.Entries().ToDictionary(entry => entry.Entity, entry =>
            (State: entry.State, Current: entry.CurrentValues.Clone(), Original: entry.OriginalValues.Clone(),
                Modified: entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).ToArray(),
                Temporary: entry.Properties.Where(property => property.IsTemporary).Select(property => property.Metadata.Name).ToArray()),
            ReferenceEqualityComparer.Instance);
        return () =>
        {
            var detectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
            context.ChangeTracker.AutoDetectChangesEnabled = false;
            try
            {
                foreach (var entry in context.ChangeTracker.Entries().ToArray())
                {
                    if (!entries.ContainsKey(entry.Entity)) entry.State = EntityState.Detached;
                }

                foreach (var (tracked, snapshot) in entries)
                {
                    var entry = context.Entry(tracked);
                    entry.CurrentValues.SetValues(snapshot.Current);
                    entry.OriginalValues.SetValues(snapshot.Original);
                    entry.State = snapshot.State;
                    foreach (var name in snapshot.Temporary) entry.Property(name).IsTemporary = true;
                    if (snapshot.State == EntityState.Modified)
                    {
                        foreach (var property in entry.Properties) property.IsModified = snapshot.Modified.Contains(property.Metadata.Name);
                    }
                }

                if (entity is not null)
                {
                    entity.Id = id;
                    if (entity is IConcurrency source && version.HasValue) source.ConcurrencyVersion = version.Value;
                }
            }
            finally
            {
                context.ChangeTracker.AutoDetectChangesEnabled = detectChanges;
            }
        };
    }

    private async Task<(TEntity entity, RepositoryActionResult action)> WriteCoreAsync(TEntity entity, bool allowInsert, CancellationToken cancellationToken)
    {
        var context = this.Options.DbContext;
        // A staged copy may name an already tracked root. Merge into that instance rather than
        // attaching a second instance with the same key, preserving aggregate identity and ownership.
        var mergeOptions = this.Options.MergeOptions;
        if (mergeOptions is null && entity is not null && context.ChangeTracker.Entries<TEntity>()
            .Any(entry => Equals(entry.Entity.Id, entity.Id) && !ReferenceEquals(entry.Entity, entity)))
        {
            mergeOptions = new GenericEntityMergeStrategy.Options();
        }

        if (mergeOptions is not null)
        {
            var merged = await GenericEntityMergeStrategy.MergeAsync(context, entity, mergeOptions,
                _ => this.Options.EnableOptimisticConcurrency ? this.Options.VersionGenerator() : null,
                allowInsert, cancellationToken).AnyContext();
            var saved = merged.ThrowIfFailed().Value;
            var action = context.Entry(saved).State == EntityState.Added ? RepositoryActionResult.Inserted : RepositoryActionResult.Updated;
            await this.SaveIfEnabledAsync(cancellationToken).AnyContext();

            return (saved, action);
        }

        if (entity is null)
        {
            return (null, RepositoryActionResult.None);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var hasKey = allowInsert
            ? !IsDefaultId(entity.Id)
            : entity.Id is not null && context.Entry(entity) is { IsKeySet: true, State: not EntityState.Added and not EntityState.Deleted };
        var existing = hasKey
            ? await this.FindOneAsync(entity.Id, new FindOptions<TEntity> { NoTracking = true }, cancellationToken).AnyContext()
            : null;
        if (existing is null)
        {
            if (!allowInsert)
            {
                throw new ResultException(Result.Failure(new NotFoundError($"{typeof(TEntity).Name} was not found.")));
            }

            await this.StageInsertAsync(entity, cancellationToken).AnyContext();
        }
        else
        {
            this.StageUpdate(entity);
        }

        await this.SaveIfEnabledAsync(cancellationToken).AnyContext();
        return (entity, existing is null ? RepositoryActionResult.Inserted : RepositoryActionResult.Updated);
    }

    private async Task SaveIfEnabledAsync(CancellationToken cancellationToken)
    {
        if (this.Options.Autosave)
        {
            foreach (var entry in this.Options.DbContext.ChangeTracker.Entries())
            {
                TypedLogger.LogEntityState(this.Logger, Constants.LogKey, entry.Entity.GetType().Name, entry.IsKeySet, entry.State);
            }

            await this.Options.DbContext.SaveChangesAsync(cancellationToken).AnyContext();
        }
    }

    private async Task StageInsertAsync(TEntity entity, CancellationToken cancellationToken)
    {
        var context = this.Options.DbContext;
        TypedLogger.LogUpsert(this.Logger, Constants.LogKey, "insert", context.GetType().Name, context.ContextId.ToString(), typeof(TEntity).Name, entity.Id, false, context.Database.CurrentTransaction?.TransactionId);

        if (entity is IConcurrency concurrencyEntity)
        {
            concurrencyEntity.ConcurrencyVersion = this.Options.VersionGenerator();
        }

        await context.Set<TEntity>().AddAsync(entity, cancellationToken).AnyContext();
    }

    private void StageUpdate(TEntity entity)
    {
        var context = this.Options.DbContext;
        var isTracked = context.ChangeTracker.Entries<TEntity>().Any(e => Equals(e.Entity.Id, entity.Id));
        TypedLogger.LogUpsert(this.Logger, Constants.LogKey, "update", context.GetType().Name, context.ContextId.ToString(), typeof(TEntity).Name, entity.Id, isTracked, context.Database.CurrentTransaction?.TransactionId);

        if (entity is IConcurrency concurrencyEntity && this.Options.EnableOptimisticConcurrency)
        {
            var originalVersion = concurrencyEntity.ConcurrencyVersion;
            concurrencyEntity.ConcurrencyVersion = this.Options.VersionGenerator();
            this.Logger.LogDebug("[{LogKey}] update entity with optimistic concurrency (type={EntityType}, id={EntityId}, tracked={EntityTracked}, originalVersion={OriginalVersion}, newVersion={NewVersion})", Constants.LogKey, typeof(TEntity).Name, entity.Id, isTracked, originalVersion, concurrencyEntity.ConcurrencyVersion);

            if (!isTracked)
            {
                context.Update(entity);
            }

            context.Entry(entity).Property(nameof(IConcurrency.ConcurrencyVersion)).OriginalValue = originalVersion;
        }
        else if (!isTracked)
        {
            context.Update(entity);
        }
    }

    /// <summary>
    /// Deletes the entity with the provided identifier.
    /// </summary>
    /// <param name="id">The identifier of the entity to delete.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation.</param>
    /// <returns>A <see cref="RepositoryActionResult"/> indicating the result of the delete operation.</returns>
    /// <example>
    /// var result = await repository.DeleteAsync(entityId);
    /// if (result == RepositoryActionResult.Deleted)
    /// {
    /// Console.WriteLine("Entity was successfully deleted.");
    /// }
    /// </example>
    public virtual async Task<RepositoryActionResult> DeleteAsync(object id, CancellationToken cancellationToken = default)
    {
        if (id == null)
        {
            return RepositoryActionResult.None;
        }

        TypedLogger.LogDelete(this.Logger, Constants.LogKey, this.Options.DbContext.ContextId.ToString(), this.Options.DbContext.GetType().Name, typeof(TEntity).Name, id, this.Options.DbContext.Database.CurrentTransaction?.TransactionId);
        var existingEntity = await this.FindOneAsync(id, cancellationToken: cancellationToken).AnyContext();
        if (existingEntity is not null)
        {
            this.Options.DbContext.Remove(existingEntity);

            if (this.Options.Autosave)
            {
                await this.Options.DbContext.SaveChangesAsync(cancellationToken).AnyContext();
            }

            return RepositoryActionResult.Deleted;
        }

        return RepositoryActionResult.NotFound;
    }

    /// <summary>
    /// Deletes the specified entity.
    /// </summary>
    /// <param name="entity">The entity to delete.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A <see cref="RepositoryActionResult"/> representing the result of the delete operation.</returns>
    /// <example>
    /// Here's how you can use the DeleteAsync method:
    /// <code>
    /// var result = await repository.DeleteAsync(entity);
    /// if (result == RepositoryActionResult.Deleted)
    /// {
    /// // Entity was successfully deleted.
    /// }
    /// else
    /// {
    /// // Handle the case where the entity was not deleted.
    /// }
    /// </code>
    /// </example>
    public virtual async Task<RepositoryActionResult> DeleteAsync(
        TEntity entity,
        CancellationToken cancellationToken = default)
    {
        if (entity is null || entity.Id == null)
        {
            return RepositoryActionResult.NotFound;
        }

        return await this.DeleteAsync(entity.Id, cancellationToken).AnyContext();
    }

    /// <inheritdoc />
    public virtual async Task<long> DeleteSetAsync(
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        return await this.DeleteSetAsync([], options, cancellationToken).AnyContext();
    }

    /// <inheritdoc />
    public virtual async Task<long> DeleteSetAsync(
        ISpecification<TEntity> specification,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        return await this.DeleteSetAsync([specification], options, cancellationToken).AnyContext();
    }

    /// <inheritdoc />
    public virtual async Task<long> DeleteSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
    {
        var query = this.BuildSetQuery(specifications, options);

        var affected = await query.ExecuteDeleteAsync(cancellationToken).AnyContext();

        return affected;
    }

    // Helper method to check if Id is at its default value
    private static bool IsDefaultId(object id)
    {
        if (id == null)
        {
            return true; // null is considered default for reference types like string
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
            // Add other types as needed (e.g., short, byte, custom structs)
            _ => Equals(id, Activator.CreateInstance(idType)) // Fallback for value types
        };
    }

    private IQueryable<TEntity> BuildSetQuery(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options)
    {
        var query = this.Options.DbContext.Set<TEntity>().AsQueryable();

        foreach (var specification in specifications.SafeNull())
        {
            query = query.Where(specification.ToExpression());
        }

        if (options?.NoTracking == true)
        {
            query = query.AsNoTracking();
        }

        if (options?.Distinct?.Expression != null)
        {
            query = query.GroupBy(options.Distinct.Expression).Select(g => g.FirstOrDefault());
        }
        else if (options?.Distinct != null)
        {
            query = query.Distinct();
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

        query = orderedQuery ?? query;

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
        /// <param name="transactionId">The transaction id used by the operation.</param>
        [LoggerMessage(0, LogLevel.Debug, "[{LogKey}] repository: upsert - {EntityUpsertType} (context={DbContextType}/{DbContextId}, type={EntityType}, id={EntityId}, tracked={EntityTracked}, trxId={TransactionId})")]
        public static partial void LogUpsert(ILogger logger, string logKey, string entityUpsertType, string dbContextType, string dbContextId, string entityType, object entityId, bool entityTracked, Guid? transactionId);

        /// <summary>
        /// Writes a log entry for the delete operation.
        /// </summary>
        /// <param name="logger">The logger that receives diagnostic events.</param>
        /// <param name="logKey">The structured logging key.</param>
        /// <param name="dbContextType">The db context type used by the operation.</param>
        /// <param name="dbContextId">The db context id used by the operation.</param>
        /// <param name="entityType">The name of the entity type.</param>
        /// <param name="entityId">The entity identifier.</param>
        /// <param name="transactionId">The transaction id used by the operation.</param>
        [LoggerMessage(1, LogLevel.Debug, "[{LogKey}] repository: delete (context={DbContextType}/{DbContextId}, type={EntityType}, id={EntityId}, trxId={TransactionId})")]
        public static partial void LogDelete(ILogger logger, string logKey, string dbContextType, string dbContextId, string entityType, object entityId, Guid? transactionId);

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
