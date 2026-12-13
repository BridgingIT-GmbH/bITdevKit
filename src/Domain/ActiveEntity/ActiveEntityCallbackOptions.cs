// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using System;
using System.Threading;
using System.Threading.Tasks;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;

/// <summary>
/// Options class to hold all before/after callback functions
/// </summary>
/// <example><code>var callbacks = new ActiveEntityCallbackOptions&lt;Customer, Guid&gt;();</code></example>
public class ActiveEntityCallbackOptions<TEntity, TId>
    where TEntity : class, IEntity
{
    /// <summary>Gets or sets the behaviors that stage changes together with this write.</summary>
    /// <example><code>callbacks.TransactionalBehaviors = [outboxBehavior];</code></example>
    public IReadOnlyList<IActiveEntityTransactionalBehavior<TEntity>> TransactionalBehaviors { get; set; } = [];

    /// <summary>Gets or sets the behavior callback executed inside the provider's write rollback boundary.</summary>
    /// <remarks>Providers advertising SupportsWriteBehaviorCallbacks invoke this once before lifecycle callbacks.</remarks>
    /// <example><code>callbacks.BeforeWriteAsync = RunBehaviorsAsync;</code></example>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> BeforeWriteAsync { get; set; }

    /// <summary>
    /// Gets or sets the callback invoked before the insert operation.
    /// </summary>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> BeforeInsertAsync { get; set; }

    /// <summary>
    /// Gets or sets the callback invoked after the insert operation.
    /// </summary>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> AfterInsertAsync { get; set; }

    /// <summary>
    /// Gets or sets the callback invoked before the update operation.
    /// </summary>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> BeforeUpdateAsync { get; set; }

    /// <summary>
    /// Gets or sets the callback invoked after the update operation.
    /// </summary>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> AfterUpdateAsync { get; set; }

    /// <summary>
    /// Gets or sets the callback invoked before the upsert operation.
    /// </summary>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> BeforeUpsertAsync { get; set; }

    /// <summary>
    /// Gets or sets the callback invoked after the upsert operation.
    /// </summary>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> AfterUpsertAsync { get; set; }

    /// <summary>
    /// Gets or sets the callback invoked before the delete operation.
    /// </summary>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> BeforeDeleteAsync { get; set; }

    /// <summary>
    /// Gets or sets the callback invoked after the delete operation.
    /// </summary>
    public Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> AfterDeleteAsync { get; set; }
}
