// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>Stages property history on the EF context that performs an ActiveEntity write.</summary>
/// <example><code>configuration.For&lt;Order, int&gt;().AddChangeHistoryBehavior&lt;Order, int, Store&gt;();</code></example>
public sealed class ActiveEntityChangeHistoryBehavior<TEntity, TId, TContext> :
    ActiveEntityBehaviorBase<TEntity>, IActiveEntityTransactionalBehavior<TEntity>
    where TEntity : class, IEntity
    where TContext : DbContext
{
    private readonly TContext context;
    private readonly ChangeHistoryOptions options;
    private readonly ChangeHistoryCapture<TEntity, TContext> capture;

    /// <summary>Uses the shared history policies, serializer and current user for this scope.</summary>
    /// <example><code>var behavior = new ActiveEntityChangeHistoryBehavior&lt;Order, int, Store&gt;(db, options, logger);</code></example>
    public ActiveEntityChangeHistoryBehavior(TContext context, ChangeHistoryOptions options,
        ILogger<ActiveEntityChangeHistoryBehavior<TEntity, TId, TContext>> logger,
        ICurrentUserAccessor currentUserAccessor = null, ISerializer serializer = null)
    {
        this.context = context;
        this.options = options;
        this.capture = new(context, options, logger, this.LoadSnapshotAsync, currentUserAccessor, serializer);
    }

    /// <summary>Requests a database-generated key before staging insert history.</summary>
    /// <example><code>var needsKey = behavior.RequiresGeneratedKey;</code></example>
    public bool RequiresGeneratedKey => !ChangeHistoryCaptureScope.IsSuppressed;

    /// <summary>Indicates whether this operation should capture set updates.</summary>
    /// <example><code>var enabled = behavior.CapturesUpdateSet;</code></example>
    public bool CapturesUpdateSet => !ChangeHistoryCaptureScope.IsSuppressed &&
        this.options.GetEntityOptions(typeof(TEntity)) is { CaptureUpdateSet: true, UpdateSetMode: not ChangeHistoryCaptureMode.Disabled };

    /// <summary>Checks context ownership. Deletes have no property history.</summary>
    /// <example><code>await behavior.StageAsync(order, db, true, ct);</code></example>
    public Task<Result<Action>> StageAsync(TEntity entity, object persistenceContext, bool before, CancellationToken cancellationToken) =>
        Task.FromResult(ReferenceEquals(this.context, persistenceContext)
            ? Result<Action>.Success(null)
            : Result<Action>.Failure(new InvalidOperationError("Change history must use the ActiveEntity write context.")));

    /// <summary>Captures the persisted target and acknowledges the caller's fluent changes on commit.</summary>
    /// <example><code>await behavior.StageWriteAsync(input, stored, RepositoryActionResult.Updated, db, true, ct);</code></example>
    public async Task<Result<Action>> StageWriteAsync(TEntity entity, TEntity target, RepositoryActionResult action,
        object persistenceContext, bool hasOriginalValues, CancellationToken cancellationToken)
    {
        var acknowledge = await this.capture.PrepareCaptureAsync(
            target, action == RepositoryActionResult.Inserted, cancellationToken, entity, hasOriginalValues);
        return Result<Action>.Success(acknowledge);
    }

    internal async Task<int> UpdateSetAsync(TContext writeContext, IQueryable<TEntity> query,
        EntityFrameworkEntityUpdateSet<TEntity> update, Func<Task<int>> execute, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(writeContext, this.context))
        {
            throw new InvalidOperationException("Change history must use the ActiveEntity write context.");
        }

        var settings = this.options.GetEntityOptions(typeof(TEntity));
        var assignments = ChangeHistoryCapture<TEntity, TContext>.GetAssignments(update);
        var limit = settings.UpdateSetMaxAffectedRows ?? this.options.DefaultUpdateSetMaxAffectedRows;
        var before = await query.AsNoTracking().Take(limit == int.MaxValue ? limit : limit + 1).ToListAsync(cancellationToken);
        var operationId = GuidGenerator.CreateSequential();
        if (before.Count > limit && settings.UpdateSetMode == ChangeHistoryCaptureMode.Required)
        {
            throw new InvalidOperationException($"ChangeHistory update for {typeof(TEntity).Name} exceeds the limit of {limit} entities.");
        }

        var affected = await execute();
        if (affected == 0) { return 0; }

        var history = this.context.Set<ChangeHistoryEntry>();
        if (before.Count > limit)
        {
            history.Add(this.capture.CreateBulkSummaryEntry(operationId, affected,
                $"ChangeHistory update for {typeof(TEntity).Name} affected {affected} entities, exceeding the limit of {limit}.", settings));
        }
        else
        {
            // The assignment may have changed a column used by the original filter.
            var keys = before.Select(e => (TId)e.Id).ToArray();
            var keyName = this.KeyName();
            var after = await this.context.Set<TEntity>().AsNoTracking()
                .Where(e => keys.Contains(EF.Property<TId>(e, keyName)))
                .ToDictionaryAsync(e => e.Id, cancellationToken);
            if (affected != before.Count || after.Count != affected)
            {
                throw new InvalidOperationException("The selected entities changed while capturing update history.");
            }

            foreach (var baseline in before)
            {
                history.AddRange(this.capture.CompareAssignedProperties(
                    after[baseline.Id], baseline, settings, assignments, operationId, affected));
            }
        }

        await this.context.SaveChangesAsync(cancellationToken);
        return affected;
    }

    private string KeyName() => this.context.Model.FindEntityType(typeof(TEntity)).FindPrimaryKey().Properties.Single().Name;

    private Task<TEntity> LoadSnapshotAsync(object id, IFindOptions<TEntity> options, CancellationToken cancellationToken)
    {
        var query = this.context.Set<TEntity>().AsNoTracking();
        foreach (var include in (options.Includes ?? []).Insert(options.Include))
        {
            query = query.Include(include.Path);
        }

        var keyName = this.KeyName();
        var key = (TId)id;
        return query.SingleOrDefaultAsync(e => EF.Property<TId>(e, keyName).Equals(key), cancellationToken);
    }
}
