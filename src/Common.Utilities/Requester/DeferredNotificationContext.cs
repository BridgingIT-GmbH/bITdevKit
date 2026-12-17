// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Isolates deferred notifications by DI scope, execution flow, and transaction attempt.</summary>
/// <param name="logger">Records publication failures after commit.</param>
/// <param name="lifetime">Supplies the shutdown token for dispatch when a host lifetime is available.</param>
/// <example><code>services.AddNotifier(); // Registers this scope for transaction-aware publication.</code></example>
public sealed class DeferredNotificationContext(
    ILogger<DeferredNotificationContext> logger, IHostApplicationLifetime lifetime = null)
{
    private readonly AsyncLocal<Attempt> current = new();

    /// <summary>Starts collecting notifications for a transaction attempt in the current execution flow.</summary>
    /// <param name="owner">The transaction instance used to recognize nested calls.</param>
    /// <param name="requestId">The request identifier to log if publication fails after commit.</param>
    /// <returns>An attempt to dispose when the transaction ends. Disposal discards any notifications still attached.</returns>
    /// <example>
    /// <code>
    /// using var attempt = context.Begin(transaction, requestId);
    /// await saveChanges();
    /// await transaction.CommitAsync(cancellationToken);
    /// if (attempt.Detach() is { } dispatch)
    /// {
    ///     await dispatch();
    /// }
    /// </code>
    /// </example>
    public Attempt Begin(object owner, string requestId) => new(this, owner, requestId);

    /// <summary>Isolates notifications scheduled during one handler invocation within an existing transaction.</summary>
    /// <returns>A child attempt, or <see langword="null"/> when there is no current attempt.</returns>
    /// <example>
    /// <code>
    /// using var retry = context.BeginRetry();
    /// var result = await next();
    /// if (result.IsSuccess)
    /// {
    ///     retry?.CompleteRetry();
    /// }
    /// </code>
    /// </example>
    public Attempt BeginRetry() => this.current.Value is { } parent ? new(this, parent.Owner, null) : null;

    /// <summary>Shares the current attempt with a nested call only when both use the same transaction instance.</summary>
    /// <param name="owner">The transaction used by the nested call.</param>
    /// <returns>Null for a matching owner. Otherwise, a scope that suspends scheduling until disposal.</returns>
    /// <example><code>using var scope = context.Join(transaction);</code></example>
    public IDisposable Join(object owner)
        => ReferenceEquals(this.current.Value?.Owner, owner) ? null : new Suspension(this);

    /// <summary>Queues a notification and a copy of its publication options on the current attempt.</summary>
    /// <typeparam name="T">The declared notification type.</typeparam>
    /// <param name="notifier">The notifier that will publish the notification after commit.</param>
    /// <param name="notification">The notification instance to retain until dispatch.</param>
    /// <param name="options">Publication settings, or <see langword="null"/> to use Notifier defaults.</param>
    /// <returns>True if the current attempt accepted the notification. A missing or closed attempt returns false.</returns>
    /// <example><code>var scheduled = context.TrySchedule(notifier, change, options);</code></example>
    public bool TrySchedule<T>(INotifier notifier, T notification, PublishOptions options)
        where T : class, INotification
    {
        var attempt = this.current.Value;
        if (attempt is null)
        {
            return false;
        }

        var copy = options?.Copy();
        var type = notification.GetType();
        return attempt.Add(new Pending(type, notification.NotificationId, token => type == typeof(T)
            ? notifier.PublishAsync(notification, copy, token)
            : notifier.PublishDynamicAsync(notification, copy, token)));
    }

    private async Task DispatchAsync(List<Pending> items, string requestId)
    {
        using var suspension = new Suspension(this);
        var token = lifetime?.ApplicationStopping ?? CancellationToken.None;
        foreach (var item in items)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var result = await item.Publish(token).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Subscriber exceptions and Result messages may contain sensitive payload values.
            }

            try
            {
                logger.LogError("[{LogKey}] publication after commit failed (type={NotificationType}, id={NotificationId}, requestId={RequestId})",
                    "NOT", item.Type.FullName, item.Id, requestId);
            }
            catch (Exception)
            {
                // A failed log sink must not change the committed result or stop the remaining deliveries.
            }
        }
    }

    /// <summary>Holds one deferred publication and the metadata needed to log a delivery failure.</summary>
    /// <param name="Type">The runtime notification type.</param>
    /// <param name="Id">The notification identifier.</param>
    /// <param name="Publish">The operation to invoke after commit with the host shutdown token.</param>
    /// <example>
    /// <code>
    /// var item = new DeferredNotificationContext.Pending(change.GetType(), change.NotificationId,
    ///     token => notifier.PublishAsync(change, cancellationToken: token));
    /// </code>
    /// </example>
    public sealed record Pending(Type Type, Guid Id, Func<CancellationToken, Task<IResult>> Publish);

    private sealed class Suspension : IDisposable
    {
        private readonly DeferredNotificationContext context;
        private readonly Attempt previous;

        public Suspension(DeferredNotificationContext context)
        {
            this.context = context;
            this.previous = context.current.Value;
            context.current.Value = null;
        }

        public void Dispose() => this.context.current.Value = this.previous;
    }

    /// <summary>Collects notifications for a transaction or a single handler retry until the caller completes or discards it.</summary>
    /// <remarks>Dispose nested attempts in reverse order to restore the previous execution flow.</remarks>
    /// <example><code>using var attempt = context.Begin(transaction, requestId);</code></example>
    public sealed class Attempt : IDisposable
    {
        private readonly DeferredNotificationContext context;
        private readonly Attempt previous;
        private readonly string requestId;
        private readonly Lock gate = new();
        private List<Pending> pending = [];

        /// <summary>Sets this attempt as the current one and saves the previous attempt for disposal.</summary>
        /// <param name="context">The scoped context that tracks pending publications.</param>
        /// <param name="owner">The transaction instance shared by nested calls.</param>
        /// <param name="requestId">The request identifier for publication failure logs.</param>
        /// <example><code>using var attempt = new DeferredNotificationContext.Attempt(context, transaction, requestId);</code></example>
        public Attempt(DeferredNotificationContext context, object owner, string requestId)
        {
            this.context = context;
            this.Owner = owner;
            this.requestId = requestId;
            this.previous = context.current.Value;
            context.current.Value = this;
        }

        /// <summary>Gets the transaction instance used to match nested calls by reference.</summary>
        /// <example><code>var sameTransaction = ReferenceEquals(attempt.Owner, transaction);</code></example>
        public object Owner { get; }

        /// <summary>Appends a publication to this attempt in delivery order.</summary>
        /// <param name="item">The publication to retain.</param>
        /// <returns>True if accepted, or false if the attempt has already closed.</returns>
        /// <example><code>var accepted = attempt.Add(item);</code></example>
        public bool Add(Pending item)
        {
            lock (this.gate)
            {
                if (this.pending is null)
                {
                    return false;
                }

                this.pending.Add(item);
                return true;
            }
        }

        /// <summary>Transfers a successful retry's pending notifications to its parent attempt and closes the retry.</summary>
        /// <remarks>Call once on an active child returned by <see cref="BeginRetry"/>. Dispose a failed retry without completing it.</remarks>
        /// <example><code>if (result.IsSuccess) retry?.CompleteRetry();</code></example>
        public void CompleteRetry()
        {
            lock (this.gate)
            {
                lock (this.previous.gate)
                {
                    this.previous.pending?.AddRange(this.pending);
                }

                this.pending = null;
            }
        }

        /// <summary>Closes this attempt and hands its pending notifications to the caller for publication after commit.</summary>
        /// <returns>A delegate to invoke once after commit, or <see langword="null"/> when no work remains.</returns>
        /// <example><code>if (attempt.Detach() is { } dispatch) await dispatch();</code></example>
        public Func<Task> Detach()
        {
            lock (this.gate)
            {
                var items = this.pending;
                this.pending = null;
                return items?.Count > 0 ? () => this.context.DispatchAsync(items, this.requestId) : null;
            }
        }

        /// <summary>Discards any remaining notifications and restores the previous attempt.</summary>
        /// <example><code>using var attempt = context.Begin(transaction, requestId);</code></example>
        public void Dispose()
        {
            lock (this.gate)
            {
                this.pending = null;
            }

            this.context.current.Value = this.previous;
        }
    }
}
