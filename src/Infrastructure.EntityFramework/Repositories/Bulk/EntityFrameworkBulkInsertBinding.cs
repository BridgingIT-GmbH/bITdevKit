// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.EntityFrameworkCore;

/// <summary>Associates a decorated bulk inserter with the exact EF context that owns its transaction.</summary>
/// <example><code>var bulk = binding.Resolve();</code></example>
public sealed class EntityFrameworkBulkInsertBinding<TEntity, TContext>(TContext context, Func<IEntityBulkInserter<TEntity>> resolve)
    where TEntity : class, IEntity
    where TContext : DbContext
{
    /// <summary>Gets the scoped context backing this bulk inserter.</summary>
    /// <example><code>var sameContext = ReferenceEquals(binding.Context, providerContext);</code></example>
    public TContext Context { get; } = context ?? throw new ArgumentNullException(nameof(context));

    /// <summary>Resolves the decorated inserter when a compatible provider requests it.</summary>
    /// <example><code>var result = await binding.Resolve().InsertAsync(customers, ct);</code></example>
    public Func<IEntityBulkInserter<TEntity>> Resolve { get; } = resolve ?? throw new ArgumentNullException(nameof(resolve));
}
