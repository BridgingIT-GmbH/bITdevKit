// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using Microsoft.EntityFrameworkCore;

/// <summary>Routes change history restores through the configured ActiveEntity lifecycle.</summary>
/// <example><code>var result = await store.FindAsync(id, settings, ct);</code></example>
public interface IActiveEntityChangeHistoryStore<TEntity, TContext>
    where TEntity : class, IEntity
    where TContext : DbContext
{
    /// <summary>Loads the tracked entity and configured restore paths with its normal visibility rules.</summary>
    /// <example><code>var result = await store.FindAsync(id, settings, ct);</code></example>
    Task<Result<TEntity>> FindAsync(object id, ChangeHistoryEntityOptions settings, CancellationToken cancellationToken);

    /// <summary>Saves restored values and the restore rows in one write.</summary>
    /// <example><code>await store.UpdateAsync(customer, rows, ct);</code></example>
    Task<Result<TEntity>> UpdateAsync(TEntity entity, IReadOnlyList<ChangeHistoryEntry> rows, CancellationToken cancellationToken);
}

/// <summary>Uses the scoped EF provider and behaviors to restore an ActiveEntity without a repository.</summary>
/// <example><code>configurator.AddChangeHistoryBehavior&lt;Store&gt;();</code></example>
public sealed class ActiveEntityChangeHistoryStore<TEntity, TId, TContext>(
    TContext context,
    IActiveEntityEntityProvider<TEntity, TId> provider,
    IEnumerable<IActiveEntityBehavior<TEntity>> behaviors) : IActiveEntityChangeHistoryStore<TEntity, TContext>
    where TEntity : ActiveEntity<TEntity, TId>
    where TContext : DbContext
{
    /// <inheritdoc />
    /// <example><code>var result = await store.FindAsync(id, settings, ct);</code></example>
    public Task<Result<TEntity>> FindAsync(object id, ChangeHistoryEntityOptions settings, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(provider.TransactionIdentity, ActiveEntityContextScope.GetTransactionIdentity(context)))
        {
            return Task.FromResult(Result<TEntity>.Failure(new InvalidOperationError("Restore requires the ActiveEntity write context.")));
        }

        var options = ChangeHistoryCapture<TEntity, TContext>.CreateSnapshotFindOptions(settings);
        options.NoTracking = false;
        return ActiveEntity<TEntity, TId>.FindOneAsync(new(provider, behaviors), id, options, cancellationToken);
    }

    /// <inheritdoc />
    /// <example><code>await store.UpdateAsync(customer, rows, ct);</code></example>
    public Task<Result<TEntity>> UpdateAsync(TEntity entity, IReadOnlyList<ChangeHistoryEntry> rows, CancellationToken cancellationToken)
    {
        var restoreContext = new ActiveEntityContext<TEntity, TId>(provider, [.. behaviors, new RestoreBehavior(rows)]);
        return entity.UpdateAsync(restoreContext, cancellationToken);
    }

    // Stage after the provider has taken its rollback snapshot. Failed and rolled-back restores leave no added rows.
    private sealed class RestoreBehavior(IReadOnlyList<ChangeHistoryEntry> rows) :
        ActiveEntityBehaviorBase<TEntity>, IActiveEntityTransactionalBehavior<TEntity>
    {
        /// <inheritdoc />
        /// <example><code>await behavior.StageAsync(customer, db, false, ct);</code></example>
        public Task<Result<Action>> StageAsync(TEntity entity, object persistenceContext, bool before, CancellationToken cancellationToken)
        {
            if (!before)
            {
                ((TContext)persistenceContext).Set<ChangeHistoryEntry>().AddRange(rows);
            }

            return Task.FromResult(Result<Action>.Success(null));
        }
    }
}
