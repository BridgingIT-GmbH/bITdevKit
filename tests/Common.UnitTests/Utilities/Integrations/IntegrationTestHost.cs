// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

/// <summary>Provides a private host, clock and observable counters for integration feature tests.</summary>
/// <example><code>await using var sut = IntegrationTestHost.BuildHost(services => services.AddLogging());</code></example>
public sealed class IntegrationTestHost : IAsyncDisposable, ILoggerProvider
{
    private readonly MeterListener listener = new();

    private IntegrationTestHost(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(this.Clock);
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(this));
        configure?.Invoke(services);
        this.Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        this.listener.InstrumentPublished = (instrument, subscription) =>
        {
            if (instrument.Meter.Name == "bdk")
            {
                subscription.EnableMeasurementEvents(instrument);
            }
        };
        this.listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => this.Measurements.Enqueue((instrument.Name, value)));
        this.listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => this.Measurements.Enqueue((instrument.Name, value)));
        this.listener.Start();
    }

    /// <summary>Gets the service provider under test.</summary>
    /// <example><code>var client = sut.Services.GetRequiredService&lt;IHttpClientFactory&gt;();</code></example>
    public ServiceProvider Services { get; }

    /// <summary>Gets the host's manual clock.</summary>
    /// <example><code>sut.Clock.Advance(TimeSpan.FromMinutes(1));</code></example>
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    /// <summary>Gets captured events and structured log fields.</summary>
    /// <example><code>var events = sut.Events.ToArray();</code></example>
    public ConcurrentQueue<(LogLevel Level, string Text, KeyValuePair<string, object>[] Fields)> Events { get; } = new();

    /// <summary>Gets measurements emitted by the shared DevKit meter.</summary>
    /// <example><code>var samples = sut.Measurements.ToArray();</code></example>
    public ConcurrentQueue<(string Name, double Value)> Measurements { get; } = new();

    /// <summary>Builds a separate host for each registration order.</summary>
    /// <example><code>await using var sut = IntegrationTestHost.BuildHost();</code></example>
    public static IntegrationTestHost BuildHost(Action<IServiceCollection> configure = null) => new(configure);

    /// <summary>Collects observations from registered gauges.</summary>
    /// <example><code>sut.Observe();</code></example>
    public void Observe() => this.listener.RecordObservableInstruments();

    /// <inheritdoc />
    /// <example><code>var logger = sut.CreateLogger("Shipping");</code></example>
    public ILogger CreateLogger(string categoryName) => new Sink(this);

    /// <inheritdoc />
    /// <example><code>sut.Dispose();</code></example>
    public void Dispose() => this.listener.Dispose();

    /// <inheritdoc />
    /// <example><code>await sut.DisposeAsync();</code></example>
    public async ValueTask DisposeAsync()
    {
        this.Dispose();
        await this.Services.DisposeAsync();
    }

    /// <summary>Counts source calls while holding completion until a test releases the result.</summary>
    /// <example><code>var pending = new IntegrationTestHost.PendingSource&lt;string&gt;();</code></example>
    public sealed class PendingSource<T>
    {
        private int calls;
        private readonly TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets the number of callers that reached the source.</summary>
        /// <example><code>source.Calls.ShouldBe(1);</code></example>
        public int Calls => Volatile.Read(ref this.calls);

        /// <summary>Starts a cancellable wait.</summary>
        /// <example><code>var wait = source.ReadAsync(token);</code></example>
        public Task<T> ReadAsync(CancellationToken token)
        {
            Interlocked.Increment(ref this.calls);
            return this.completion.Task.WaitAsync(token);
        }

        /// <summary>Completes all pending reads.</summary>
        /// <example><code>source.Release(value);</code></example>
        public void Release(T value) => this.completion.SetResult(value);
    }

    /// <summary>Substitutes a counter and a deterministic response for network I/O.</summary>
    /// <example><code>var handler = new IntegrationTestHost.Transport(_ => new HttpResponseMessage());</code></example>
    public sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int calls;

        /// <summary>Gets the number of actual dispatches.</summary>
        /// <example><code>transport.Calls.ShouldBe(0);</code></example>
        public int Calls => Volatile.Read(ref this.calls);

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref this.calls);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Sink(IntegrationTestHost host) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
            host.Events.Enqueue((logLevel, formatter(state, exception), (state as IEnumerable<KeyValuePair<string, object>>)?.ToArray() ?? []));
    }
}
