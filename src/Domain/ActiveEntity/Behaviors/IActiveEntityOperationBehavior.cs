// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

/// <summary>Wraps operations for the Active Entity types declared in an AddActiveEntity callback.</summary>
/// <example><code>services.AddActiveEntity(c => c.AddBehavior&lt;ModuleMetricsBehavior&gt;());</code></example>
public interface IActiveEntityOperationBehavior
{
    /// <summary>Executes the next operation boundary once and returns its result.</summary>
    /// <typeparam name="TResult">The operation's result type.</typeparam>
    /// <param name="entityType">The concrete Active Entity type.</param>
    /// <param name="providerType">The concrete persistence provider type.</param>
    /// <param name="operation">The name of the Active Entity operation.</param>
    /// <param name="next">The remaining operation and its lifecycle hooks.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The operation's result.</returns>
    /// <example><code>var result = await behavior.ExecuteAsync(typeof(Order), provider.GetType(), "InsertAsync", next, ct);</code></example>
    Task<TResult> ExecuteAsync<TResult>(
        Type entityType, Type providerType, string operation, Func<Task<TResult>> next, CancellationToken cancellationToken);
}

/// <summary>Provides an optional execution wrapper around a complete Active Entity operation, including its lifecycle hooks.</summary>
/// <typeparam name="TEntity">The entity type handled by the behavior.</typeparam>
/// <example><code>builder.WithBehavior&lt;ActiveEntityProfilingBehavior&lt;Order&gt;&gt;();</code></example>
public interface IActiveEntityOperationBehavior<TEntity> : IActiveEntityBehavior<TEntity>
    where TEntity : class, IEntity
{
    /// <summary>Executes the next operation boundary exactly once and returns its result.</summary>
    /// <typeparam name="TResult">The result type returned by the operation.</typeparam>
    /// <param name="operation">The calling Active Entity operation name.</param>
    /// <param name="next">The remaining operation and its before/after hooks.</param>
    /// <param name="cancellationToken">The application's cancellation token.</param>
    /// <returns>The unmodified business result.</returns>
    /// <example><code>var result = await behavior.ExecuteAsync("InsertAsync", () =&gt; entity.InsertAsync(context), cancellationToken);</code></example>
    Task<TResult> ExecuteAsync<TResult>(
        string operation,
        Func<Task<TResult>> next,
        CancellationToken cancellationToken = default
    );

    /// <summary>Executes an operation with the provider type available for diagnostics.</summary>
    /// <typeparam name="TResult">The operation's result type.</typeparam>
    /// <param name="operation">The calling ActiveEntity operation name.</param>
    /// <param name="providerType">The concrete type of the provider serving the operation.</param>
    /// <param name="next">The remaining operation and its lifecycle hooks.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The unmodified operation result.</returns>
    /// <example><code>await behavior.ExecuteAsync("FindOneAsync", provider.GetType(), next, cancellationToken);</code></example>
    Task<TResult> ExecuteAsync<TResult>(
        string operation, Type providerType, Func<Task<TResult>> next, CancellationToken cancellationToken = default) =>
        this.ExecuteAsync(operation, next, cancellationToken);
}
