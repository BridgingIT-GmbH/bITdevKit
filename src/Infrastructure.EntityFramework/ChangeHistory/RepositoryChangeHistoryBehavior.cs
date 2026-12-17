// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Persists pending entity change sets and configured direct mutations as EF Core ChangeHistory rows.
/// </summary>
/// <typeparam name="TEntity">The repository entity type.</typeparam>
/// <typeparam name="TContext">The EF Core context type.</typeparam>
/// <example>
/// <code>
/// services.AddEntityFrameworkRepository&lt;Customer, CustomerDbContext&gt;()
///     .WithBehavior&lt;RepositoryChangeHistoryBehavior&lt;Customer, CustomerDbContext&gt;&gt;();
/// </code>
/// </example>
public class RepositoryChangeHistoryBehavior<TEntity, TContext> : IGenericRepository<TEntity>
    where TEntity : class, IEntity
    where TContext : DbContext
{
    private readonly ChangeHistoryOptions options;
    private readonly ChangeHistoryCapture<TEntity, TContext> capture;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepositoryChangeHistoryBehavior{TEntity,TContext}" /> class.
    /// </summary>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="context">The EF Core context used by the decorated repository.</param>
    /// <param name="inner">The decorated repository.</param>
    /// <param name="options">The ChangeHistory options.</param>
    /// <param name="currentUserAccessor">The current-user accessor.</param>
    /// <param name="serializer">The value serializer.</param>
    /// <example><code>var behavior = new RepositoryChangeHistoryBehavior&lt;Customer, Store&gt;(logs, db, repository, options);</code></example>
    public RepositoryChangeHistoryBehavior(
        ILoggerFactory loggerFactory,
        TContext context,
        IGenericRepository<TEntity> inner,
        ChangeHistoryOptions options = null,
        ICurrentUserAccessor currentUserAccessor = null,
        ISerializer serializer = null)
    {
        EnsureArg.IsNotNull(context, nameof(context));
        EnsureArg.IsNotNull(inner, nameof(inner));

        this.Logger = loggerFactory?.CreateLogger<RepositoryChangeHistoryBehavior<TEntity, TContext>>() ??
            NullLoggerFactory.Instance.CreateLogger<RepositoryChangeHistoryBehavior<TEntity, TContext>>();
        this.Context = context;
        this.Inner = inner;
        this.options = options ?? new ChangeHistoryOptions();
        this.capture = new(context, this.options, this.Logger, inner.FindOneAsync, currentUserAccessor, serializer);
    }

    /// <summary>
    /// Gets the logger used for diagnostics.
    /// </summary>
    protected ILogger<RepositoryChangeHistoryBehavior<TEntity, TContext>> Logger { get; }

    /// <summary>
    /// Gets the EF Core context used for persistence.
    /// </summary>
    protected TContext Context { get; }

    /// <summary>
    /// Gets the decorated repository.
    /// </summary>
    protected IGenericRepository<TEntity> Inner { get; }

    /// <inheritdoc />
    /// <example><code>await repository.InsertAsync(customer, ct);</code></example>
    public async Task<TEntity> InsertAsync(TEntity entity, CancellationToken cancellationToken = default)
    {
        var transaction = await this.BeginChangeHistoryTransactionAsync(cancellationToken).AnyContext();
        try
        {
            var result = await this.Inner.InsertAsync(entity, cancellationToken).AnyContext();
            var capture = await this.capture.PrepareCaptureAsync(result ?? entity, true, cancellationToken).AnyContext();
            await this.Context.SaveChangesAsync(cancellationToken).AnyContext();
            capture?.Invoke();

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken).AnyContext();
            }

            return result;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    /// <inheritdoc />
    /// <example><code>await repository.InsertSetAsync(customers, ct);</code></example>
    public async Task<IEnumerable<TEntity>> InsertSetAsync(
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
    {
        var items = entities.SafeNull().Where(e => e is not null).ToList();
        if (items.Count == 0)
        {
            return [];
        }

        var transaction = await this.BeginChangeHistoryTransactionAsync(cancellationToken).AnyContext();
        try
        {
            var result = (await this.Inner.InsertSetAsync(items, cancellationToken).AnyContext())
                .SafeNull()
                .Where(e => e is not null)
                .ToList();
            var captures = new List<Action>(result.Count);
            foreach (var entity in result)
            {
                captures.Add(await this.capture.PrepareCaptureAsync(entity, true, cancellationToken).AnyContext());
            }

            await this.Context.SaveChangesAsync(cancellationToken).AnyContext();
            foreach (var capture in captures)
            {
                capture?.Invoke();
            }

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken).AnyContext();
            }

            return result;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    /// <inheritdoc />
    /// <example><code>await repository.UpdateAsync(customer, ct);</code></example>
    public async Task<TEntity> UpdateAsync(TEntity entity, CancellationToken cancellationToken = default)
    {
        if (ChangeHistoryCaptureScope.IsSuppressed)
        {
            return await this.Inner.UpdateAsync(entity, cancellationToken).AnyContext();
        }

        var capture = await this.capture.PrepareCaptureAsync(entity, false, cancellationToken).AnyContext();
        var result = await this.Inner.UpdateAsync(entity, cancellationToken).AnyContext();
        capture?.Invoke();

        return result;
    }

    /// <inheritdoc />
    /// <example><code>await repository.UpsertAsync(customer, ct);</code></example>
    public async Task<(TEntity entity, RepositoryActionResult action)> UpsertAsync(TEntity entity, CancellationToken cancellationToken = default)
    {
        var isCreate = await this.IsCreateAsync(entity, cancellationToken).AnyContext();
        if (isCreate)
        {
            var transaction = await this.BeginChangeHistoryTransactionAsync(cancellationToken).AnyContext();
            try
            {
                var result = await this.Inner.UpsertAsync(entity, cancellationToken).AnyContext();
                var createCapture = await this.capture.PrepareCaptureAsync(result.entity ?? entity, true, cancellationToken).AnyContext();
                await this.Context.SaveChangesAsync(cancellationToken).AnyContext();
                createCapture?.Invoke();

                if (transaction is not null)
                {
                    await transaction.CommitAsync(cancellationToken).AnyContext();
                }

                return result;
            }
            finally
            {
                if (transaction is not null)
                {
                    await transaction.DisposeAsync();
                }
            }
        }

        var capture = await this.capture.PrepareCaptureAsync(entity, false, cancellationToken).AnyContext();
        var updateResult = await this.Inner.UpsertAsync(entity, cancellationToken).AnyContext();
        capture?.Invoke();

        return updateResult;
    }

    /// <inheritdoc />
    public async Task<long> UpdateSetAsync(
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.CaptureUpdateSetAsync([], set, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<long> UpdateSetAsync(
        ISpecification<TEntity> specification,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.CaptureUpdateSetAsync([specification], set, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<long> UpdateSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.CaptureUpdateSetAsync(specifications, set, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<RepositoryActionResult> DeleteAsync(object id, CancellationToken cancellationToken = default)
        => await this.Inner.DeleteAsync(id, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<RepositoryActionResult> DeleteAsync(TEntity entity, CancellationToken cancellationToken = default)
        => await this.Inner.DeleteAsync(entity, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<long> DeleteSetAsync(IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
        => await this.Inner.DeleteSetAsync(options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<long> DeleteSetAsync(
        ISpecification<TEntity> specification,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.DeleteSetAsync(specification, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<long> DeleteSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.DeleteSetAsync(specifications, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(object id, CancellationToken cancellationToken = default)
        => await this.Inner.ExistsAsync(id, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> FindAllAsync(IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
        => await this.Inner.FindAllAsync(options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> FindAllAsync(
        ISpecification<TEntity> specification,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.FindAllAsync(specification, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> FindAllAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.FindAllAsync(specifications, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<IEnumerable<TProjection>> ProjectAllAsync<TProjection>(
        Expression<Func<TEntity, TProjection>> projection,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.ProjectAllAsync(projection, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<IEnumerable<TProjection>> ProjectAllAsync<TProjection>(
        ISpecification<TEntity> specification,
        Expression<Func<TEntity, TProjection>> projection,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.ProjectAllAsync(specification, projection, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<IEnumerable<TProjection>> ProjectAllAsync<TProjection>(
        IEnumerable<ISpecification<TEntity>> specifications,
        Expression<Func<TEntity, TProjection>> projection,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.ProjectAllAsync(specifications, projection, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<TEntity> FindOneAsync(object id, IFindOptions<TEntity> options = null, CancellationToken cancellationToken = default)
        => await this.Inner.FindOneAsync(id, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<TEntity> FindOneAsync(
        ISpecification<TEntity> specification,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.FindOneAsync(specification, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<TEntity> FindOneAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        IFindOptions<TEntity> options = null,
        CancellationToken cancellationToken = default)
        => await this.Inner.FindOneAsync(specifications, options, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<long> CountAsync(ISpecification<TEntity> specification, CancellationToken cancellationToken = default)
        => await this.Inner.CountAsync(specification, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<long> CountAsync(IEnumerable<ISpecification<TEntity>> specifications, CancellationToken cancellationToken = default)
        => await this.Inner.CountAsync(specifications, cancellationToken).AnyContext();

    /// <inheritdoc />
    public async Task<long> CountAsync(CancellationToken cancellationToken = default)
        => await this.Inner.CountAsync(cancellationToken).AnyContext();

    private async Task<bool> IsCreateAsync(TEntity entity, CancellationToken cancellationToken)
    {
        if (entity is null || IsDefaultId(entity.Id))
        {
            return true;
        }

        var existing = await this.Inner.FindOneAsync(
            entity.Id,
            ChangeHistoryCapture<TEntity, TContext>.CreateSnapshotFindOptions(this.options.GetEntityOptions(typeof(TEntity))),
            cancellationToken).AnyContext();

        return existing is null;
    }

    private async Task<long> CaptureUpdateSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options,
        CancellationToken cancellationToken)
    {
        EnsureArg.IsNotNull(set, nameof(set));

        var entityOptions = this.options.GetEntityOptions(typeof(TEntity));
        if (entityOptions?.CaptureUpdateSet != true)
        {
            return await this.Inner.UpdateSetAsync(specifications, set, options, cancellationToken).AnyContext();
        }

        var updateBuilder = new EntityFrameworkEntityUpdateSet<TEntity>();
        set(updateBuilder);
        var assignments = ChangeHistoryCapture<TEntity, TContext>.GetAssignments(updateBuilder);
        if (assignments.Length == 0)
        {
            return await this.Inner.UpdateSetAsync(specifications, set, options, cancellationToken).AnyContext();
        }

        var findOptions = options is null
            ? ChangeHistoryCapture<TEntity, TContext>.CreateSnapshotFindOptions(entityOptions)
            : new FindOptions<TEntity>
            {
                NoTracking = true,
                Include = options.Include,
                Includes = options.Includes,
                Order = options.Order,
                Orders = options.Orders,
                Skip = options.Skip,
                Take = options.Take,
                Distinct = options.Distinct,
                Hierarchy = options.Hierarchy
            };
        var before = (await this.Inner.FindAllAsync(specifications, findOptions, cancellationToken).AnyContext()).ToArray();
        var maxAffectedRows = entityOptions.UpdateSetMaxAffectedRows ?? this.options.DefaultUpdateSetMaxAffectedRows;
        if (before.Length > maxAffectedRows)
        {
            var message = $"ChangeHistory bulk capture for {typeof(TEntity).Name} matched {before.Length} entities, exceeding the limit of {maxAffectedRows}.";
            if (entityOptions.UpdateSetMode == ChangeHistoryCaptureMode.Required)
            {
                throw new InvalidOperationException(message);
            }

            this.Logger.LogWarning("{LogKey} skipped change history bulk capture because matched rows exceeded limit (type={EntityType}, count={Count}, limit={Limit})", BridgingIT.DevKit.Common.Constants.LogKey, typeof(TEntity).Name, before.Length, maxAffectedRows);

            var summaryBulkOperationId = GuidGenerator.CreateSequential();
            var transaction = await this.BeginChangeHistoryTransactionAsync(cancellationToken).AnyContext();
            try
            {
                var affectedRows = await this.Inner.UpdateSetAsync(specifications, set, options, cancellationToken).AnyContext();
                this.Context.Set<ChangeHistoryEntry>().Add(this.capture.CreateBulkSummaryEntry(summaryBulkOperationId, before.Length, message, entityOptions));
                await this.Context.SaveChangesAsync(cancellationToken).AnyContext();
                if (transaction is not null)
                {
                    await transaction.CommitAsync(cancellationToken).AnyContext();
                }

                return affectedRows;
            }
            finally
            {
                if (transaction is not null)
                {
                    await transaction.DisposeAsync();
                }
            }
        }

        var updateTransaction = await this.BeginChangeHistoryTransactionAsync(cancellationToken).AnyContext();
        var affected = await this.Inner.UpdateSetAsync(specifications, set, options, cancellationToken).AnyContext();
        if (affected == 0 || before.Length == 0)
        {
            if (updateTransaction is not null)
            {
                await updateTransaction.CommitAsync(cancellationToken).AnyContext();
                await updateTransaction.DisposeAsync();
            }

            return affected;
        }

        var bulkOperationId = GuidGenerator.CreateSequential();
        var rows = new List<ChangeHistoryEntry>();
        foreach (var baseline in before)
        {
            var current = await this.Inner.FindOneAsync(
                baseline.Id,
                new FindOptions<TEntity> { NoTracking = true },
                cancellationToken).AnyContext();
            if (current is null)
            {
                continue;
            }

            rows.AddRange(this.capture.CompareAssignedProperties(
                current,
                baseline,
                entityOptions,
                assignments,
                bulkOperationId,
                before.Length));
        }

        if (rows.Count > 0)
        {
            this.Context.Set<ChangeHistoryEntry>().AddRange(rows);
            await this.Context.SaveChangesAsync(cancellationToken).AnyContext();
        }

        if (updateTransaction is not null)
        {
            await updateTransaction.CommitAsync(cancellationToken).AnyContext();
            await updateTransaction.DisposeAsync();
        }

        return affected;
    }

    private async Task<IDbContextTransaction> BeginChangeHistoryTransactionAsync(CancellationToken cancellationToken)
    {
        if (this.Context.Database.CurrentTransaction is not null || this.Context.Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory")
        {
            return null;
        }

        return await this.Context.Database.BeginTransactionAsync(cancellationToken).AnyContext();
    }

    private static bool IsDefaultId(object id)
    {
        if (id is null)
        {
            return true;
        }

        var type = id.GetType();
        return type.IsValueType && Equals(id, Activator.CreateInstance(type));
    }
}
