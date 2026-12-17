// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;

/// <summary>Allows a provider to execute a set update with the current context's transactional behaviors.</summary>
/// <example><code>await provider.UpdateSetAsync(specs, set, options, behaviors, ct);</code></example>
public interface IActiveEntityTransactionalUpdateSetProvider<TEntity>
    where TEntity : class, IEntity
{
    /// <summary>Executes the filtered update and its behavior writes in one transaction.</summary>
    /// <example><code>await provider.UpdateSetAsync([filter], set, options, behaviors, ct);</code></example>
    Task<Result<long>> UpdateSetAsync(
        IEnumerable<ISpecification<TEntity>> specifications,
        Action<IEntityUpdateSet<TEntity>> set,
        IFindOptions<TEntity> options,
        IReadOnlyList<IActiveEntityTransactionalBehavior<TEntity>> behaviors,
        CancellationToken cancellationToken);
}
