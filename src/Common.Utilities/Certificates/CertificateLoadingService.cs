// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Completes one initial attempt per startup name before any hosted web server binds.</summary>
/// <example><code>services.AddCertificates(c => c.Add("client", b => b.FromFile(path).OnStartup()));</code></example>
public sealed class CertificateLoadingService(CertificateProvider provider) : IHostedLifecycleService
{
    /// <inheritdoc />
    /// <example><code>await service.StartingAsync(cancellationToken);</code></example>
    public Task StartingAsync(CancellationToken cancellationToken) => provider.LoadStartupAsync(cancellationToken);

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
