// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.CircuitBreaker;

/// <summary>Overrides one client's transient retry, breaker, concurrency and timeout settings.</summary>
/// <example><code>client.WithResilience(r =&gt; r.WithRetries(1).WithRateLimit(5));</code></example>
public sealed class HttpResilienceBuilder
{
    internal bool enabled;
    internal int retries = 2;
    internal TimeSpan delay = TimeSpan.FromMilliseconds(200);
    internal TimeSpan total = TimeSpan.FromSeconds(30);
    internal TimeSpan attempt = TimeSpan.FromSeconds(10);
    internal int throughput = 10;
    internal TimeSpan breakDuration = TimeSpan.FromSeconds(30);
    internal int limit;

    internal HttpResilienceBuilder() { }

    /// <summary>Sets the maximum transient retries across the entire logical operation.</summary>
    /// <example><code>resilience.WithRetries(2);</code></example>
    public HttpResilienceBuilder WithRetries(int retries)
    {
        this.retries = retries;
        return this;
    }

    /// <summary>Sets the base exponential delay. An explicit Retry-After takes precedence.</summary>
    /// <example><code>resilience.WithRetryDelay(TimeSpan.FromMilliseconds(100));</code></example>
    public HttpResilienceBuilder WithRetryDelay(TimeSpan delay)
    {
        this.delay = delay;
        return this;
    }

    /// <summary>Sets the total operation deadline.</summary>
    /// <example><code>resilience.WithTotalTimeout(TimeSpan.FromSeconds(15));</code></example>
    public HttpResilienceBuilder WithTotalTimeout(TimeSpan timeout)
    {
        this.total = timeout;
        return this;
    }

    /// <summary>Limits the time spent in a single attempt including any simulated delay.</summary>
    /// <example><code>resilience.WithAttemptTimeout(TimeSpan.FromSeconds(3));</code></example>
    public HttpResilienceBuilder WithAttemptTimeout(TimeSpan timeout)
    {
        this.attempt = timeout;
        return this;
    }

    /// <summary>Sets the minimum sample count for the breaker and how long it remains open.</summary>
    /// <example><code>resilience.WithCircuitBreaker(5, TimeSpan.FromSeconds(10));</code></example>
    public HttpResilienceBuilder WithCircuitBreaker(int minimumThroughput, TimeSpan breakDuration)
    {
        this.throughput = minimumThroughput;
        this.breakDuration = breakDuration;
        return this;
    }

    /// <summary>Limits concurrent logical requests without queuing them.</summary>
    /// <example><code>resilience.WithRateLimit(20);</code></example>
    public HttpResilienceBuilder WithRateLimit(int maximumConcurrency)
    {
        this.limit = maximumConcurrency;
        return this;
    }

    internal void Configure(IConfiguration configuration, HttpClientConfigurationBuilder code)
    {
        var section = configuration?.GetSection("Resilience");
        this.enabled = code.resilient ?? section?.GetValue<bool?>("Enabled") ?? configuration?.GetValue<bool>("Resilience") ?? false;
        this.retries = section?.GetValue<int?>("Retries") ?? this.retries;
        this.delay = section?.GetValue<TimeSpan?>("RetryDelay") ?? this.delay;
        this.total = section?.GetValue<TimeSpan?>("TotalTimeout") ?? this.total;
        this.attempt = section?.GetValue<TimeSpan?>("AttemptTimeout") ?? this.attempt;
        this.throughput = section?.GetValue<int?>("MinimumThroughput") ?? this.throughput;
        this.breakDuration = section?.GetValue<TimeSpan?>("BreakDuration") ?? this.breakDuration;
        this.limit = section?.GetValue<int?>("RateLimit") ?? this.limit;
        foreach (var configure in code.resilience) { configure(this); }

        if (this.retries is < 0 or > 100 || this.delay.TotalMilliseconds is < 0 or > int.MaxValue ||
            this.attempt.TotalMilliseconds is <= 0 or > int.MaxValue || this.total.TotalMilliseconds is <= 0 or > int.MaxValue ||
            this.throughput < 2 || this.breakDuration.TotalMilliseconds is < 500 or > int.MaxValue || this.limit < 0)
        {
            throw new InvalidOperationException("Invalid HTTP resilience settings.");
        }
    }
}

/// <summary>Runs a single Microsoft HTTP retry and breaker pipeline for a named client.</summary>
/// <example><code>client.WithResilience();</code></example>
public sealed class HttpResilience
{
    private static readonly ResiliencePropertyKey<HttpOperation> Current = new("bdk.operation");
    private readonly ResiliencePipeline<HttpResponseMessage> pipeline;
    private readonly int limit;
    private int active;

    internal HttpResilience(HttpClientProfile client)
    {
        var settings = client.resilience;
        this.limit = settings.limit;
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage> { TimeProvider = client.time };
        if (settings.retries > 0)
        {
            builder.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = settings.retries,
                ShouldRetryAfterHeader = false,
                ShouldHandle = args =>
                {
                    var current = args.Context.Properties.GetValue(Current, null);
                    if (current == null || !current.canRetry || current.retries >= settings.retries ||
                        !Transient(args.Outcome) || args.Context.CancellationToken.IsCancellationRequested)
                    {
                        return ValueTask.FromResult(false);
                    }

                    var after = args.Outcome.Result?.Headers.RetryAfter;
                    var delay = after?.Delta ?? after?.Date - client.time.GetUtcNow();
                    current.delay = delay.HasValue ? (delay.Value < TimeSpan.Zero ? TimeSpan.Zero : delay.Value)
                        : TimeSpan.FromMilliseconds(Math.Min(int.MaxValue,
                            settings.delay.TotalMilliseconds * Math.Pow(2, current.retries) * (0.5 + Random.Shared.NextDouble())));
                    return ValueTask.FromResult(current.delay < current.timeout - client.time.GetElapsedTime(current.start));
                },
                DelayGenerator = args => new ValueTask<TimeSpan?>(args.Context.Properties.GetValue(Current, null).delay),
                OnRetry = args =>
                {
                    var operation = args.Context.Properties.GetValue(Current, null);
                    operation.retries++;
                    operation.delays += args.RetryDelay;
                    return ValueTask.CompletedTask;
                }
            });
        }

        this.pipeline = builder.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
        {
            MinimumThroughput = settings.throughput,
            FailureRatio = 0.5,
            BreakDuration = settings.breakDuration,
            SamplingDuration = TimeSpan.FromSeconds(30),
            ShouldHandle = args => ValueTask.FromResult(Transient(args.Outcome)),
            OnOpened = _ => Transition("Open"),
            OnHalfOpened = _ => Transition("HalfOpen"),
            OnClosed = _ => Transition("Closed")
        }).Build();

        ValueTask Transition(string state)
        {
            client.recorder.Transition(state);
            return ValueTask.CompletedTask;
        }
    }

    internal async Task<HttpResponseMessage> ExecuteAsync(HttpOperation operation, Func<CancellationToken, Task<HttpResponseMessage>> send,
        CancellationToken token)
    {
        if (this.limit > 0 && Interlocked.Increment(ref this.active) > this.limit)
        {
            Interlocked.Decrement(ref this.active);
            operation.throttled++;
            throw new OutboundRequestException("Throttled");
        }

        var context = ResilienceContextPool.Shared.Get(token);
        context.Properties.Set(Current, operation);
        try
        {
            return await this.pipeline.ExecuteAsync(ctx => new ValueTask<HttpResponseMessage>(send(ctx.CancellationToken)), context)
                .ConfigureAwait(false);
        }
        catch (BrokenCircuitException)
        {
            throw new OutboundRequestException("CircuitOpen");
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
            if (this.limit > 0) { Interlocked.Decrement(ref this.active); }
        }
    }

    private static bool Transient(Outcome<HttpResponseMessage> result) =>
        result.Exception is HttpRequestException and not OutboundRequestException or TimeoutException ||
        (int?)result.Result?.StatusCode is 408 or 429 or >= 500 and < 600;
}
