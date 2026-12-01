// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Defines a named typed handler that executes inside a worker-owned dependency injection scope.</summary>
/// <typeparam name="TRequest">The immutable input supplied for each invocation.</typeparam>
/// <typeparam name="TResult">The value returned by the handler.</typeparam>
/// <example><code>var operation = new BackgroundWorkOperation&lt;int, int&gt;("double",
///     (_, request, _) =&gt; Task.FromResult(Result&lt;int&gt;.Success(request * 2)));</code></example>
public sealed class BackgroundWorkOperation<TRequest, TResult>
{
    private readonly Func<IServiceProvider, TRequest, CancellationToken, Task<Result<TResult>>> executeAsync;
    private readonly Func<TResult, bool> isPartial;

    /// <summary>Creates an operation definition that can be reused across invocations.</summary>
    /// <param name="name">The stable operation name included in worker logs and work status.</param>
    /// <param name="executeAsync">The handler invoked with scoped services and the worker token.</param>
    /// <param name="isPartial">An optional classifier for successful results with partial outcomes.</param>
    /// <example><code>var operation = new BackgroundWorkOperation&lt;int, int&gt;("identity",
    ///     (_, request, _) =&gt; Task.FromResult(Result&lt;int&gt;.Success(request)));</code></example>
    public BackgroundWorkOperation(
        string name,
        Func<IServiceProvider, TRequest, CancellationToken, Task<Result<TResult>>> executeAsync,
        Func<TResult, bool> isPartial = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(executeAsync);
        this.Name = name;
        this.executeAsync = executeAsync;
        this.isPartial = isPartial;
    }

    /// <summary>Gets the stable operation name used for observability.</summary>
    /// <example><code>var operationName = operation.Name;</code></example>
    public string Name { get; }

    internal async Task<BackgroundWorkExecution> ExecuteAsync(
        IServiceProvider services, TRequest request, CancellationToken cancellationToken)
    {
        var result = await this.executeAsync(services, request, cancellationToken).ConfigureAwait(false);
        return new(result, result.IsSuccess && this.isPartial?.Invoke(result.Value) == true);
    }
}
