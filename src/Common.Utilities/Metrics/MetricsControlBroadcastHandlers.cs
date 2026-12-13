// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>Provides bounded process-local idempotency for metrics handler side effects.</summary>
/// <example><code>if (tracker.TryBegin(context.BroadcastId)) { /* apply once */ }</code></example>
public sealed class MetricsControlBroadcastExecutionTracker
{
    private const int Capacity = 1024;
    private readonly object sync = new();
    private readonly HashSet<Guid> entries = [];
    private readonly Queue<Guid> insertionOrder = [];

    /// <summary>Reserves a broadcast identifier exactly once within the bounded recent set.</summary>
    /// <param name="broadcastId">The Broadcast publication identifier.</param>
    /// <returns><c>true</c> only for the first observed execution.</returns>
    /// <example><code>var first = tracker.TryBegin(context.BroadcastId);</code></example>
    public bool TryBegin(Guid broadcastId)
    {
        if (broadcastId == Guid.Empty)
        {
            return false;
        }

        lock (this.sync)
        {
            if (!this.entries.Add(broadcastId))
            {
                return false;
            }

            this.insertionOrder.Enqueue(broadcastId);
            while (this.insertionOrder.Count > Capacity)
            {
                this.entries.Remove(this.insertionOrder.Dequeue());
            }

            return true;
        }
    }
}

/// <summary>Applies transient switches independently of metrics-provider I/O.</summary>
/// <param name="control">The local flags and code scopes.</param>
/// <param name="storage">The background writer reconciler.</param>
/// <param name="queries">The durable read cache.</param>
/// <param name="executions">The bounded duplicate tracker.</param>
/// <example><code>services.AddBroadcasting().AddHandler&lt;MetricsControlBroadcast, MetricsControlBroadcastHandler&gt;();</code></example>
public sealed class MetricsControlBroadcastHandler(MetricsControl control, MetricsStorageCoordinator storage,
    IMetricsStorageQueryService queries, MetricsControlBroadcastExecutionTracker executions) : IBroadcastHandler<MetricsControlBroadcast>
{
    /// <inheritdoc />
    public Task HandleAsync(MetricsControlBroadcast payload, BroadcastContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((payload.Activity & ~MetricsActivity.All) != 0 || payload.Activity == MetricsActivity.None || payload.Enabled is null && payload.Generation < 1)
            throw new ArgumentException("Invalid metrics command.");
        if (!executions.TryBegin(context.BroadcastId)) return Task.CompletedTask;
        if (payload.Enabled is { } enabled) control.ApplyGlobal(payload.Activity, enabled);
        else { storage.ResetLocal(payload.Generation); queries.Invalidate(); }

        return Task.CompletedTask;
    }
}
