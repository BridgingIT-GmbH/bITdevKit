// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Provides an already started lifetime for standalone service collections without a generic host.</summary>
/// <example><code>var lifetime = services.GetService&lt;IHostApplicationLifetime&gt;() ?? IntegrationLifetime.Standalone;</code></example>
public sealed class IntegrationLifetime : IHostApplicationLifetime
{
    private IntegrationLifetime() { }

    /// <summary>Gets the passive lifetime used when no host owns startup or shutdown.</summary>
    /// <example><code>var lifetime = IntegrationLifetime.Standalone;</code></example>
    public static IHostApplicationLifetime Standalone { get; } = new IntegrationLifetime();

    CancellationToken IHostApplicationLifetime.ApplicationStarted => new(true);

    CancellationToken IHostApplicationLifetime.ApplicationStopping => default;

    CancellationToken IHostApplicationLifetime.ApplicationStopped => default;

    void IHostApplicationLifetime.StopApplication() { }
}
