// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Resolves the configured node identity or a machine-and-process default.</summary>
/// <param name="options">The shared Broadcasting configuration.</param>
/// <example><code>services.AddSingleton&lt;IBroadcastNodeIdentityProvider, DefaultBroadcastNodeIdentityProvider&gt;();</code></example>
public sealed class DefaultBroadcastNodeIdentityProvider(BroadcastingOptions options)
    : IBroadcastNodeIdentityProvider
{
    /// <inheritdoc />
    public string GetNodeIdentity()
    {
        var identity = string.IsNullOrWhiteSpace(options.NodeIdentity)
            ? $"{Environment.MachineName}:{Environment.ProcessId}"
            : options.NodeIdentity.Trim();

        if (identity.Length > 256)
        {
            throw new InvalidOperationException(
                "Broadcast node identity cannot exceed 256 characters."
            );
        }

        return identity;
    }
}

/// <summary>
/// Registers the local node after application startup and removes it during graceful shutdown.
/// </summary>
/// <param name="options">The shared Broadcasting configuration.</param>
/// <param name="identityProvider">The local identity provider.</param>
/// <param name="registry">The effective node registry.</param>
/// <param name="addressResolvers">The ordered address resolvers.</param>
/// <param name="applicationLifetime">The application lifetime used to await completed host startup.</param>
/// <param name="timeProvider">The provider-neutral clock.</param>
/// <param name="metrics">The optional metrics service.</param>
/// <param name="logger">The optional structured logger.</param>
/// <param name="databaseReadyService">
/// The optional shared database-readiness coordinator. When absent, registration does not wait for
/// database readiness.
/// </param>
/// <example><code>services.AddSingleton&lt;IHostedService, BroadcastNodeLifecycleService&gt;();</code></example>
public sealed class BroadcastNodeLifecycleService(
    BroadcastingOptions options,
    IBroadcastNodeIdentityProvider identityProvider,
    IBroadcastRegistryStore registry,
    IEnumerable<IBroadcastNodeAddressResolver> addressResolvers,
    IHostApplicationLifetime applicationLifetime,
    TimeProvider timeProvider,
    IMetricsService metrics = null,
    ILogger<BroadcastNodeLifecycleService> logger = null,
    IDatabaseReadyService databaseReadyService = null
) : BackgroundWorkerService(BackgroundWorkerServiceOptions.StartupOnly(), applicationLifetime, null, logger, timeProvider)
{
    private static readonly DateTimeOffset ProcessStartedUtc = DateTimeOffset.UtcNow;
    private readonly object shutdownSync = new();
    private string identity;
    private Task shutdown;

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Registers this node and its broadcasting scopes at startup.";

    /// <inheritdoc />
    protected override bool IsEnabled => options.Enabled;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "register-broadcast-node";

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken stoppingToken)
    {
        try
        {
            options.Validate();
            if (options.StartupDelay > TimeSpan.Zero)
            {
                if (logger is not null)
                {
                    BroadcastingTypedLogger.LogRegistrationStartupDelayed(
                        logger,
                        "UTL",
                        options.StartupDelay.TotalMilliseconds);
                }

                await this.DelayAutomaticWorkAsync(options.StartupDelay, stoppingToken).ConfigureAwait(false);
            }

            if (options.WaitForDatabaseReady && databaseReadyService is not null)
            {
                if (logger is not null)
                {
                    BroadcastingTypedLogger.LogDatabaseReadinessWaiting(
                        logger,
                        "UTL",
                        options.DatabaseReadyName ?? "all",
                        options.DatabaseReadyTimeout.TotalSeconds);
                }

                await databaseReadyService
                    .WaitForReadyAsync(
                        options.DatabaseReadyName,
                        timeout: options.DatabaseReadyTimeout,
                        cancellationToken: stoppingToken)
                    .ConfigureAwait(false);

                if (logger is not null)
                {
                    BroadcastingTypedLogger.LogDatabaseReadinessSatisfied(
                        logger,
                        "UTL",
                        options.DatabaseReadyName ?? "all");
                }
            }

            this.identity = identityProvider.GetNodeIdentity();
            Uri address = null;
            foreach (var resolver in addressResolvers)
            {
                address = await resolver.ResolveAsync(stoppingToken).ConfigureAwait(false);
                if (address is not null)
                {
                    break;
                }
            }

            if (registry.Capabilities.RequiresAdvertisedAddress && address is null)
            {
                throw new InvalidOperationException(
                    "The selected Broadcasting registry requires a directly reachable receiver address."
                );
            }

            var now = this.TimeProvider.GetUtcNow();
            await registry
                .UpsertAsync(
                    new BroadcastNodeRegistrationRequest(
                        this.identity,
                        address,
                        options.Scopes.ToArray(),
                        ProcessStartedUtc,
                        now,
                        options.RegistrationLeaseEnabled
                            ? now + options.RegistrationLeaseDuration
                            : null
                    ),
                    stoppingToken
                )
                .ConfigureAwait(false);

            BroadcastingMetrics.RecordRegistration(metrics, "registered");
            if (logger is not null)
            {
                BroadcastingTypedLogger.LogNodeRegistered(
                    logger,
                    "UTL",
                    this.identity,
                    options.Scopes.Count);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            BroadcastingMetrics.RecordRegistration(metrics, "failed");
            if (logger is not null)
            {
                BroadcastingTypedLogger.LogRegistryFailure(logger, "UTL", "register", exception);
            }

            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>Concurrent and repeated host shutdown requests share one unregistration task.</remarks>
    /// <example><code>await worker.StopAsync(cancellationToken);</code></example>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        lock (this.shutdownSync)
        {
            return this.shutdown ??= this.StopCoreAsync(cancellationToken);
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (this.ExecuteTask is { IsCompleted: false } registration)
        {
            // Do not race a registration still unwinding when the worker's stop timeout expires.
            await registration.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (!options.Enabled || string.IsNullOrEmpty(this.identity))
        {
            return;
        }

        try
        {
            await registry.RemoveAsync(this.identity, cancellationToken).ConfigureAwait(false);
            BroadcastingMetrics.RecordRegistration(metrics, "unregistered");
            if (logger is not null)
            {
                BroadcastingTypedLogger.LogNodeUnregistered(logger, "UTL", this.identity);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Graceful shutdown cancellation must not fail the host.
        }
        catch (Exception exception)
        {
            if (logger is not null)
            {
                BroadcastingTypedLogger.LogRegistryFailure(logger, "UTL", "unregister", exception);
            }
        }
    }
}

/// <summary>Renews optional node leases and marks expired registrations inactive.</summary>
/// <param name="options">The shared Broadcasting configuration.</param>
/// <param name="identityProvider">The local identity provider.</param>
/// <param name="registry">The effective node registry.</param>
/// <param name="applicationLifetime">The host application lifetime.</param>
/// <param name="timeProvider">The provider-neutral clock.</param>
/// <param name="databaseReadyService">The optional shared database-readiness coordinator.</param>
/// <param name="logger">The logger for lease worker operations.</param>
/// <example><code>services.AddSingleton&lt;IHostedService, BroadcastRegistrationLeaseService&gt;();</code></example>
public sealed class BroadcastRegistrationLeaseService(
    BroadcastingOptions options,
    IBroadcastNodeIdentityProvider identityProvider,
    IBroadcastRegistryStore registry,
    IHostApplicationLifetime applicationLifetime,
    TimeProvider timeProvider,
    IDatabaseReadyService databaseReadyService = null,
    ILogger<BroadcastRegistrationLeaseService> logger = null
)
    : BackgroundWorkerService(
        new BackgroundWorkerServiceOptions
        {
            Interval = options.RegistrationLeaseRenewalInterval,
            StartupDelay = options.StartupDelay,
        },
        applicationLifetime,
        null,
        logger,
        timeProvider
    )
{
    private bool databaseReady;

    /// <summary>Initializes the lease worker using its existing hosting arguments.</summary>
    /// <example><code>services.AddHostedService&lt;BroadcastRegistrationLeaseService&gt;();</code></example>
    public BroadcastRegistrationLeaseService(BroadcastingOptions options, IBroadcastNodeIdentityProvider identityProvider,
        IBroadcastRegistryStore registry, IHostApplicationLifetime applicationLifetime, TimeProvider timeProvider,
        IDatabaseReadyService databaseReadyService)
        : this(options, identityProvider, registry, applicationLifetime, timeProvider, databaseReadyService, logger: null)
    {
    }

    /// <inheritdoc />
    /// <example><code>var description = service.Description;</code></example>
    public override string Description =>
        "Renews this node's broadcasting registration and marks nodes with expired leases inactive.";

    /// <inheritdoc />
    protected override bool IsEnabled => options.Enabled && options.RegistrationLeaseEnabled;

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        if (
            !this.databaseReady
            && options.WaitForDatabaseReady
            && databaseReadyService is not null)
        {
            await databaseReadyService
                .WaitForReadyAsync(
                    options.DatabaseReadyName,
                    timeout: options.DatabaseReadyTimeout,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            this.databaseReady = true;
        }

        var now = this.TimeProvider.GetUtcNow();
        await registry
            .RenewLeaseAsync(
                identityProvider.GetNodeIdentity(),
                now + options.RegistrationLeaseDuration,
                cancellationToken
            )
            .ConfigureAwait(false);
        await registry.ExpireLeasesAsync(now, cancellationToken).ConfigureAwait(false);
    }
}
