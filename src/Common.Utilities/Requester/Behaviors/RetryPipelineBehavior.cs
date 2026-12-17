// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;

/// <summary>
///     Retries exceptions from request handlers according to handler policy and default retry settings.
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The result response type.</typeparam>
/// <param name="loggerFactory">The factory used to create the behavior logger.</param>
/// <param name="policyCache">The handler policy cache.</param>
/// <param name="options">Default retry settings used when an attribute omits values.</param>
/// <param name="notifications">The scoped queue for notifications scheduled by a retryable handler.</param>
/// <example><code>services.AddRequester().WithBehavior(typeof(RetryPipelineBehavior&lt;,&gt;));</code></example>
public class RetryPipelineBehavior<TRequest, TResponse>(
    ILoggerFactory loggerFactory,
    ConcurrentDictionary<Type, PolicyConfig> policyCache,
    IOptions<RetryOptions> options,
    DeferredNotificationContext notifications) : PipelineBehaviorBase<TRequest, TResponse>(loggerFactory)
    where TRequest : class
    where TResponse : IResult
{
    private readonly ConcurrentDictionary<Type, PolicyConfig> policyCache = policyCache ?? throw new ArgumentNullException(nameof(policyCache));
    private readonly RetryOptions retryOptions = options?.Value ?? new RetryOptions();

    /// <summary>Creates a retry behavior for hosts without deferred publication.</summary>
    /// <example><code>var behavior = new RetryPipelineBehavior&lt;Save, IResult&gt;(factory, policies);</code></example>
    public RetryPipelineBehavior(
        ILoggerFactory loggerFactory, ConcurrentDictionary<Type, PolicyConfig> policyCache, IOptions<RetryOptions> options = null)
        : this(loggerFactory, policyCache, options, null)
    {
    }

    /// <inheritdoc/>
    protected override bool CanProcess(TRequest request, Type handlerType)
    {
        return true;
    }

    /// <inheritdoc/>
    protected override async Task<TResponse> Process(
        TRequest request,
        Type handlerType,
        Func<Task<TResponse>> next,
        CancellationToken cancellationToken)
    {
        if (!this.policyCache.TryGetValue(handlerType, out var policyConfig) || policyConfig.Retry == null)
        {
            return await next();
        }

        // Use attribute values if specified, otherwise fall back to options defaults
        var retryCount = policyConfig.Retry.Count ?? this.retryOptions.DefaultCount;
        var delayMs = policyConfig.Retry.Delay ?? this.retryOptions.DefaultDelay;

        if (!retryCount.HasValue || !delayMs.HasValue)
        {
            this.Logger.LogError("[{LogKey}] retry behavior: count or delay not specified on attribute and no default configured via RetryOptions (handler={HandlerType})", LogKey, handlerType.FullName);
            throw new InvalidOperationException("HandlerRetryAttribute.Count and Delay must be provided or default values must be configured via RetryOptions.");
        }

        if (retryCount.Value <= 0)
        {
            return await next();
        }

        var pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(),
                MaxRetryAttempts = retryCount.Value,
                Delay = TimeSpan.FromMilliseconds(delayMs.Value),
                BackoffType = DelayBackoffType.Constant,
                UseJitter = false,
                OnRetry = args =>
                {
                    this.Logger.LogWarning("[{LogKey}] retry behavior attempt {RetryAttempt} of {RetryCount} for {HandlerType} after {DelayMs} ms due to {ExceptionMessage}", LogKey, args.AttemptNumber + 1, retryCount, handlerType.Name, args.RetryDelay.TotalMilliseconds, args.Outcome.Exception?.Message);
                    return default;
                }
            })
            .Build();

        return await pipeline.ExecuteAsync(async _ =>
        {
            using var attempt = notifications?.BeginRetry();
            var result = await next().AnyContext();
            if (result.IsSuccess)
            {
                attempt?.CompleteRetry();
            }

            return result;
        }, cancellationToken).AnyContext();
    }

    /// <inheritdoc/>
    public override bool IsHandlerSpecific()
    {
        return true;
    }
}
