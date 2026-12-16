// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Runs only explicitly scheduled checks, sleeping until the earliest due endpoint.</summary>
/// <example><code>services.AddHttpClient("shipping").Configure(c => c.WithHealthCheck("health", h => h.WithInterval(TimeSpan.FromMinutes(1))));</code></example>
public sealed class ExternalApiCheckWorker : BackgroundWorkerService
{
    private readonly Schedule[] schedules;
    private readonly IExternalApiCheck checks;

    /// <summary>Builds a schedule from enabled checks without issuing requests.</summary>
    /// <example><code>var worker = new ExternalApiCheckWorker(time, transport, checks, lifetime);</code></example>
    public ExternalApiCheckWorker(TimeProvider time, IHttpClientHealthTransport transport, IExternalApiCheck checks, IHostApplicationLifetime lifetime = null)
        : base(BackgroundWorkerServiceOptions.Periodic(TimeSpan.FromMinutes(1)), lifetime ?? IntegrationLifetime.Standalone, time)
    {
        this.checks = checks;
        this.schedules = transport.Names.Where(name => checks.GetStatus(name) is { IsSuccess: true, Value.Scheduled: true })
            .Select(name => new Schedule(name, transport.GetOptions(name).Value.Interval.Value, time.GetUtcNow())).ToArray();
    }

    /// <inheritdoc />
    protected override bool IsEnabled => this.schedules.Length > 0;

    /// <inheritdoc />
    protected override Task WaitForPeriodicIterationAsync(bool first, CancellationToken cancellationToken)
    {
        var delay = this.schedules.Min(s => s.Due) - this.TimeProvider.GetUtcNow();
        return delay <= TimeSpan.Zero ? Task.CompletedTask :
            Task.Delay(delay > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delay, this.TimeProvider, cancellationToken);
    }

    /// <inheritdoc />
    protected override Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        var now = this.TimeProvider.GetUtcNow();
        return Task.WhenAll(this.schedules.Where(item => item.Due <= now).Select(async item =>
        {
            await this.checks.TestAsync(item.Name, cancellationToken).ConfigureAwait(false);
            item.Due = this.TimeProvider.GetUtcNow() + item.Interval;
        }));
    }

    private sealed class Schedule(string name, TimeSpan interval, DateTimeOffset due)
    {
        public readonly string Name = name;
        public readonly TimeSpan Interval = interval;
        public DateTimeOffset Due = due;
    }
}
