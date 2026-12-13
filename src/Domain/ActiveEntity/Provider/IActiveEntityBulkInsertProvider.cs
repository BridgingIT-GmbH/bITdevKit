// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

/// <summary>Exposes native bulk insertion on a provider bound to an ActiveEntity operation scope.</summary>
/// <example><code>var result = await provider.BulkInsertAsync(customers, ct);</code></example>
public interface IActiveEntityBulkInsertProvider<TEntity>
    where TEntity : class, IEntity
{
    /// <summary>Inserts a validated batch through the provider's native capability and returns its root-row count.</summary>
    /// <example><code>var inserted = await provider.BulkInsertAsync(customers, ct);</code></example>
    Task<Result<long>> BulkInsertAsync(IReadOnlyList<TEntity> entities, CancellationToken ct = default);
}
