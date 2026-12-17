// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Logging;

/// <summary>Applies module enablement and the logging scope to each subscriber independently.</summary>
/// <example><code>services.AddNotifier().WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior&lt;,&gt;));</code></example>
public sealed class ModuleScopeNotificationHandlerBehavior<TNotification, TResponse>(
    ILoggerFactory loggerFactory,
    IEnumerable<IModuleContextAccessor> moduleAccessors)
    : PipelineBehaviorBase<TNotification, TResponse>(loggerFactory), INotificationHandlerFilter
    where TNotification : class
    where TResponse : IResult
{
    /// <inheritdoc/>
    public override bool IsHandlerSpecific() => true;

    /// <inheritdoc/>
    public bool IsEnabled(Type handlerType) => moduleAccessors.Find(handlerType)?.Enabled != false;

    /// <inheritdoc/>
    protected override bool CanProcess(TNotification request, Type handlerType)
        => request is INotification && handlerType is not null && typeof(TResponse) == typeof(IResult);

    /// <inheritdoc/>
    protected override async Task<TResponse> Process(
        TNotification request, Type handlerType, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        var module = moduleAccessors.Find(handlerType);
        using var scope = this.Logger.BeginScope(new Dictionary<string, object>
        {
            ["ModuleName"] = module?.Name ?? "UnknownModule"
        });

        return module?.Enabled == false ? (TResponse)(IResult)Result.Success() : await next().ConfigureAwait(false);
    }
}
