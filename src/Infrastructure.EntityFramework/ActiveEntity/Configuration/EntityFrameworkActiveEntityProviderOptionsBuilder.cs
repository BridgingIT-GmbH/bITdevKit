// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

/// <summary>Configures EF Core ActiveEntity provider options that do not depend on the entity type.</summary>
/// <example><code>c.For&lt;Order, OrderId&gt;().UseEntityFrameworkProvider&lt;OrdersDbContext&gt;(p => p.WithGenericMergeStrategy());</code></example>
public class EntityFrameworkActiveEntityProviderOptionsBuilder
{
    private GenericEntityMergeStrategy.Options mergeOptions;

    /// <summary>Reconciles detached aggregate relationships through the generic EF Core merge strategy.</summary>
    /// <param name="configure">Optional settings for merge depth, navigation exclusions, and logging.</param>
    /// <returns>The builder for further configuration.</returns>
    /// <example><code>builder.WithGenericMergeStrategy(o => o.MaxDepth = 10);</code></example>
    public EntityFrameworkActiveEntityProviderOptionsBuilder WithGenericMergeStrategy(Action<GenericEntityMergeStrategy.Options> configure = null)
    {
        var options = new GenericEntityMergeStrategy.Options();
        configure?.Invoke(options);
        this.mergeOptions = options;
        return this;
    }

    internal GenericEntityMergeStrategy.Options GetMergeOptions() => this.mergeOptions;
}
