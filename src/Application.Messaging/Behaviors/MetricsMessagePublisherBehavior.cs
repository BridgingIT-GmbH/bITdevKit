// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Messaging;

using BridgingIT.DevKit.Common;

/// <summary>
/// Emits publication attempts, successful completions, failures, in-flight values, and durations.
/// </summary>
/// <example>
/// <code>
/// services.AddMessaging()
///     .WithBehavior&lt;MetricsMessagePublisherBehavior&gt;();
/// </code>
/// </example>
public class MetricsMessagePublisherBehavior(ILoggerFactory loggerFactory, IMetricsService metricsService = null)
    : MessagePublisherBehaviorBase(loggerFactory)
{
    /// <summary>
    /// Wraps message publishing and records the corresponding metrics.
    /// </summary>
    /// <typeparam name="TMessage">The message type being published.</typeparam>
    /// <param name="message">The message to publish.</param>
    /// <param name="cancellationToken">The publish cancellation token.</param>
    /// <param name="next">The next publish delegate.</param>
    public override async Task Publish<TMessage>(
        TMessage message,
        CancellationToken cancellationToken,
        MessagePublisherDelegate next)
    {
        if (message is null)
        {
            return;
        }

        if (metricsService is null || cancellationToken.IsCancellationRequested)
        {
            await next().AnyContext();
            return;
        }

        var messageName = Metrics.NormalizeTypeName(message.GetType());
        var publishSeries = Metrics.Series("bdk_messaging_publish");
        var typedPublishSeries = Metrics.Series("bdk_messaging_publish", messageName);
        var currentPublishSeries = Metrics.CurrentSeries(publishSeries);
        var currentTypedPublishSeries = Metrics.CurrentSeries(typedPublishSeries);

        metricsService.AddCounter(publishSeries);
        metricsService.AddCounter(typedPublishSeries);
        metricsService.AddUpDownCounter(currentPublishSeries, 1);
        metricsService.AddUpDownCounter(currentTypedPublishSeries, 1);

        var startedTimestamp = metricsService.StartTimestamp();

        try
        {
            await next().AnyContext(); // continue pipeline
            metricsService.AddCounter(publishSeries + "_completed");
            metricsService.AddCounter(typedPublishSeries + "_completed");
        }
        catch
        {
            metricsService.AddCounter(Metrics.FailureSeries(publishSeries));
            metricsService.AddCounter(Metrics.FailureSeries(typedPublishSeries));

            throw;
        }
        finally
        {
            metricsService.AddUpDownCounter(currentPublishSeries, -1);
            metricsService.AddUpDownCounter(currentTypedPublishSeries, -1);
            metricsService.RecordHistogramDuration(Metrics.DurationSeries(publishSeries), startedTimestamp);
            metricsService.RecordHistogramDuration(Metrics.DurationSeries(typedPublishSeries), startedTimestamp);
        }
    }
}
