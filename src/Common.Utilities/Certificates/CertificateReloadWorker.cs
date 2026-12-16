// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Processes certificate notifications, periodic fallback checks and scheduled retries after application startup.</summary>
/// <example><code>services.AddCertificates(c => c.ReloadEvery(TimeSpan.FromMinutes(10)));</code></example>
public sealed class CertificateReloadWorker : BackgroundWorkerService
{
    private readonly CertificateProvider provider;
    private DateTimeOffset nextDates;

    /// <summary>Runs the host-local schedule against the same clock as certificate validation.</summary>
    /// <example><code>var worker = new CertificateReloadWorker(provider, clock, lifetime);</code></example>
    public CertificateReloadWorker(CertificateProvider provider, TimeProvider time, IHostApplicationLifetime lifetime = null)
        : base(BackgroundWorkerServiceOptions.Periodic(TimeSpan.FromHours(1)), lifetime ?? IntegrationLifetime.Standalone, time)
    {
        this.provider = provider;
        this.nextDates = time.GetUtcNow() + TimeSpan.FromHours(1);
    }

    /// <inheritdoc />
    /// <example><code>var label = worker.Description;</code></example>
    public override string Description => "Reload named certificates and monitor their expiration.";

    /// <inheritdoc />
    protected override Task WaitForPeriodicIterationAsync(bool first, CancellationToken cancellationToken) =>
        first ? Task.CompletedTask : this.provider.WaitForWorkAsync(this.nextDates, cancellationToken);

    /// <inheritdoc />
    protected override Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        if (this.TimeProvider.GetUtcNow() >= this.nextDates)
        {
            this.provider.CheckDates();
            this.nextDates = this.TimeProvider.GetUtcNow() + TimeSpan.FromHours(1);
        }

        this.provider.RunScheduled();
        return Task.CompletedTask;
    }
}
