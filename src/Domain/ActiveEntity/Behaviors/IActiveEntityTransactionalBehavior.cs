// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using BridgingIT.DevKit.Domain.Model;

/// <summary>Stages behavior changes in the same persistence operation as an ActiveEntity write.</summary>
/// <example><code>var result = await behavior.StageAsync(entity, persistenceContext, true, cancellationToken);</code></example>
public interface IActiveEntityTransactionalBehavior<in TEntity> where TEntity : class, IEntity
{
    /// <summary>Stages changes and returns an optional action to run after confirmed commit.</summary>
    /// <param name="entity">The entity being written.</param>
    /// <param name="persistenceContext">The context performing the write.</param>
    /// <param name="before">True to stage before the mutation, false to stage after its callbacks.</param>
    /// <param name="cancellationToken">The token for the current operation.</param>
    /// <returns>The staging outcome and optional commit acknowledgement.</returns>
    /// <example><code>var result = await behavior.StageAsync(entity, persistenceContext, false, cancellationToken);</code></example>
    Task<Result<Action>> StageAsync(TEntity entity, object persistenceContext, bool before, CancellationToken cancellationToken);
}
