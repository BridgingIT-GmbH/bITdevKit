// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

/// <summary>Exercises every subset and registration order without requiring a dashboard or a particular host.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~FeatureIsolationTests</code></example>
[Trait("IntegrationPhase", "11")]
public sealed class FeatureIsolationTests
{
    /// <summary>Resolves each credential check in a standalone service collection without a host supplying logging.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CheckHealthAsync_Standalone</code></example>
    [Theory]
    [InlineData("Certificates")]
    [InlineData("AccessTokens")]
    public async Task CheckHealthAsync_Standalone(string feature)
    {
        var services = new ServiceCollection();
        if (feature == "Certificates")
        {
            services.AddCertificates(c => c.WithHealthChecks());
        }
        else
        {
            services.AddAccessTokens(t => t.WithHealthChecks());
        }

        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<HealthCheckService>();

        var report = await sut.CheckHealthAsync();

        report.Entries.Single().Key.ShouldBe(feature);
        report.Status.ShouldBe(HealthStatus.Healthy);
    }

    /// <summary>Checks independence, repeated composition, singleton identity, passive status and hosted callback counts.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BuildFeatureSubset</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildFeatureSubset(bool reverse)
    {
        for (var mask = 0; mask < 16; mask++)
        {
            var calls = 0;
            void Register(IServiceCollection services, int feature)
            {
                switch (feature)
                {
                    case 1:
                        services.AddSecrets(s => s.WithInMemory());
                        services.AddSecrets();
                        break;
                    case 2:
                        services.AddCertificates(c => c.WithHealthChecks().Add("shipping-client", source => source.OnDemand().FromFactory((_, _) =>
                        {
                            Interlocked.Increment(ref calls);
                            return Task.FromResult(Result<System.Security.Cryptography.X509Certificates.X509Certificate2>.Failure());
                        })));
                        services.AddCertificates(c => c.WithHealthChecks());
                        break;
                    case 4:
                        services.AddAccessTokens(t => t.WithHealthChecks().Add("shipping-token", source => source.FromFactory((_, _) =>
                        {
                            Interlocked.Increment(ref calls);
                            return Task.FromResult(Result<AccessToken>.Success(new AccessToken("example", DateTimeOffset.UtcNow.AddHours(1))));
                        })));
                        services.AddAccessTokens(t => t.WithHealthChecks());
                        break;
                    case 8:
                        services.AddHttpClient("shipping").Configure(c => c.WithBaseAddress("https://shipping.invalid"));
                        services.AddHttpClient("shipping").Configure(c => c.WithMetrics(false));
                        break;
                }
            }

            await using var host = IntegrationTestHost.BuildHost(services =>
            {
                foreach (var feature in reverse ? new[] { 8, 4, 2, 1 } : [1, 2, 4, 8])
                {
                    Register(services, feature & mask);
                }
            });
            var sut = host.Services;
            Check<ISecretProvider>(1);
            Check<ICertificateProvider>(2);
            Check<IAccessTokenProvider>(4);
            Check<IHttpClientStatusProvider>(8);
            Check<IExternalApiCheck>(8);
            var checks = sut.GetService<IOptions<HealthCheckServiceOptions>>()?.Value.Registrations ?? [];
            checks.Count(r => r.Name is "Certificates" or "AccessTokens" or "Secrets" or "HttpClients").ShouldBe(BitOperations.PopCount((uint)mask));
            var workers = sut.GetServices<IHostedService>().Select(s => s.GetType()).ToArray();
            workers.Distinct().Count().ShouldBe(workers.Length);
            sut.GetService<IAccessTokenStatusProvider>()?.GetAll().Value.Count.ShouldBe(1);
            sut.GetService<ICertificateStatusProvider>()?.GetAll().Value.Count.ShouldBe(1);
            sut.GetService<IHttpClientStatusProvider>()?.GetStatus().Value.Count.ShouldBe(1);
            calls.ShouldBe(0);
            if ((mask & 4) != 0)
            {
                (await sut.GetRequiredService<IAccessTokenProvider>().GetAsync("shipping-token")).IsSuccess.ShouldBeTrue();
                calls.ShouldBe(1);
            }

            void Check<T>(int bit) where T : class
            {
                var entries = sut.GetServices<T>().ToArray();
                entries.Length.ShouldBe((mask & bit) == 0 ? 0 : 1);
                if (entries.Length > 0)
                {
                    entries[0].ShouldBeSameAs(sut.GetRequiredService<T>());
                }
            }
        }
    }

    /// <summary>Checks successful and failed operations under each telemetry mode.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Instrumentation_</code></example>
    [Theory]
    [InlineData("off")]
    [InlineData("enabled")]
    [InlineData("suspended")]
    [InlineData("throwing")]
    public async Task Instrumentation_PreservesBusinessResults(string mode)
    {
        using var wire = new IntegrationTestHost.Transport(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        using var metrics = new MetricsService();
        using var paused = mode == "suspended" ? metrics.Suspend() : null;
        var failing = new FailingMetrics();
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            if (mode != "off")
            {
                services.AddSingleton<IMetricsService>(mode == "throwing" ? failing : metrics);
            }

            services.AddSecrets(s => s.WithInMemory(new Dictionary<string, string> { ["present"] = "value" }));
            services.AddCertificates(c => c.WithMetrics(mode != "off").Add("missing", certificate => certificate.OnDemand()
                .FromFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pfx"))));
            services.AddAccessTokens(t => t.WithMetrics(mode != "off")
                .Add("shipping-token", token => token.FromToken("issued", DateTimeOffset.UtcNow.AddHours(1))));
            services.AddHttpClient("shipping").ConfigurePrimaryHttpMessageHandler(() => wire)
                .Configure(c => c.WithBaseAddress("https://shipping.invalid").WithMetrics(mode != "off")
                    .WithApiKeyFromSecret("present").WithAccessToken("shipping-token"));
        });

        var sut = host.Services;
        (await sut.GetRequiredService<ISecretProvider>().GetAsync("absent")).IsFailure.ShouldBeTrue();
        (await sut.GetRequiredService<ICertificateProvider>().GetAsync("missing")).IsFailure.ShouldBeTrue();
        (await sut.GetRequiredService<IAccessTokenProvider>().GetAsync("unknown")).IsFailure.ShouldBeTrue();
        using var client = sut.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        using var response = await client.GetAsync("/orders");
        response.IsSuccessStatusCode.ShouldBeTrue();
        wire.Calls.ShouldBe(1);
        if (mode == "throwing")
        {
            failing.Calls.ShouldBeGreaterThan(0);
        }
    }

    private sealed class FailingMetrics : IMetricsService
    {
        private int attempts;

        public int Calls => this.attempts;

        public bool IsCollectionEnabled => true;

        public bool IsStorageEnabled => true;

        public TimeSpan CollectionElapsed => TimeSpan.Zero;

        public MetricsControlState GetState() => new(true, true, 0, 0, 0);

        public void Enable(MetricsActivity activities) => this.Fail();

        public void Disable(MetricsActivity activities) => this.Fail();

        public IDisposable Suspend(MetricsActivity activities) => throw new InvalidOperationException();

        public ValueTask<IDisposable> SuspendAsync(MetricsActivity activities, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public IDisposable TryBeginOperation(MetricsActivity activity) => throw new InvalidOperationException();

        public void AdvanceCollectionVersion() => this.Fail();

        public bool WasCollectionPaused(DateTimeOffset from, DateTimeOffset to) => false;

        public string Series(string family, params string[] parts) => family;

        public MetricsTimestamp StartTimestamp() => default;

        public bool IsTimestampValid(MetricsTimestamp started) => true;

        public void Increment(string family, params string[] parts) => this.Fail();

        public void IncrementFailure(string family, params string[] parts) => this.Fail();

        public void ChangeCurrent(string family, int value, params string[] parts) => this.Fail();

        public void RecordDuration(string family, MetricsTimestamp startedTimestamp, params string[] parts) => this.Fail();

        public void AddCounter(string name, long value, ReadOnlySpan<MetricTag> tags) => this.Fail();

        public void AddUpDownCounter(string name, long value, ReadOnlySpan<MetricTag> tags) => this.Fail();

        public void RecordHistogram(string name, long value, string unit, ReadOnlySpan<MetricTag> tags) => this.Fail();

        public void RecordHistogram(string name, double value, string unit, ReadOnlySpan<MetricTag> tags) => this.Fail();

        public void RecordHistogramDuration(string name, MetricsTimestamp startedTimestamp, ReadOnlySpan<MetricTag> tags) => this.Fail();

        public void SetGauge(string name, long value) => this.Fail();

        public IDisposable Track(string family, params string[] parts) => throw new InvalidOperationException();

        public IDisposable RegisterObservableGauge(string name, Func<IEnumerable<MetricGaugeMeasurement>> observe, string unit) => throw new InvalidOperationException();

        private void Fail()
        {
            Interlocked.Increment(ref this.attempts);
            throw new InvalidOperationException("Instrumentation unavailable.");
        }
    }
}
