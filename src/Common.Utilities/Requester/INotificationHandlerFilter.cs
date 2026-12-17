// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Allows a Notifier behavior to exclude a known subscriber before DI constructs it.</summary>
/// <example><code>services.AddNotifier().WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior&lt;,&gt;));</code></example>
public interface INotificationHandlerFilter
{
    /// <summary>Determines whether Notifier should resolve the specified handler in this scope.</summary>
    /// <example><code>var enabled = filter.IsEnabled(typeof(CustomerChangedHandler));</code></example>
    bool IsEnabled(Type handlerType);
}
