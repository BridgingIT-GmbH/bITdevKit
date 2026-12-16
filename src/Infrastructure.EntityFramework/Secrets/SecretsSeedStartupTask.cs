// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Runs the selected context's insert-only initialization pass after application startup.</summary>
/// <example><code>secrets.WithEntityFramework&lt;AppDbContext&gt;(configuration, ef => ef.WithSeeds());</code></example>
public sealed class SecretsSeedStartupTask<TDbContext>(SecretsConfigurationRefresh<TDbContext> initializer) : IStartupTask
    where TDbContext : DbContext, ISecretsContext
{
    /// <summary>Waits for the host's migrator, initializes missing keys and publishes the first snapshot.</summary>
    /// <example><code>await task.ExecuteAsync(stoppingToken);</code></example>
    public Task ExecuteAsync(CancellationToken cancellationToken = default) => initializer.InitializeAsync(cancellationToken);
}
