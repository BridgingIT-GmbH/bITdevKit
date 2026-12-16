// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;

/// <summary>Shows configuration structure and provider precedence without rendering any configuration values.</summary>
/// <example><code>var tree = configuration.GetRedactedDebugView();</code></example>
public static class IntegrationConfigurationDiagnostics
{
    /// <summary>Returns a value-free diagnostic tree. Imported secrets can have arbitrary keys, so path-name matching is unsafe.</summary>
    /// <example><code>var view = ((IConfigurationRoot)configuration).GetRedactedDebugView();</code></example>
    public static string GetRedactedDebugView(this IConfigurationRoot configuration) =>
        configuration.GetDebugView(static _ => "[redacted]");
}
