// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Text.Json;

/// <summary>Shares bounded optimistic writer, resource, request, and clear transitions across providers.</summary>
/// <param name="store">The provider's indexed scalar state operations.</param>
/// <param name="options">Validated lease and retention limits.</param>
/// <example><code>var result = await protocol.OpenAsync(new(current.RunId, current, writerToken), token);</code></example>
public sealed class MetricsStorageProtocol(IMetricsStorageStateStore store, MetricsStorageOptions options)
{
    private const int Attempts = 5;

    /// <summary>Creates or renews this run without replacing another run's writer.</summary>
    /// <example><code>var opened = await protocol.OpenAsync(request, token);</code></example>
    public async Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default)
    {
        if (request.WriterRunId == Guid.Empty) return Result<MetricsStorageState>.Failure("invalid-run");
        var node = request.Node ?? new NodeIdentityProvider().GetCurrent() with { RunId = request.WriterRunId };

        if (node.RunId != request.WriterRunId || !ValidNode(node)) return Result<MetricsStorageState>.Failure("invalid-node");
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var global = await this.GlobalAsync(cancellationToken).ConfigureAwait(false);
            if (!global.IsSuccess) return Result<MetricsStorageState>.Failure(global);
            var time = await store.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
            if (!time.IsSuccess) return Result<MetricsStorageState>.Failure(time);
            var read = await store.ReadStateAsync(MetricsStorageIdentity.RunStateId(node.RunId), cancellationToken).ConfigureAwait(false);
            if (!read.IsSuccess) return Result<MetricsStorageState>.Failure(read);
            var previous = read.Value;
            if (previous is not null && (previous.NodeId != node.NodeId || previous.ProcessStartedAt != node.ProcessStartedUtc.ToUnixTimeMilliseconds()))
                return Result<MetricsStorageState>.Failure("run-identity-conflict");
            if (previous is not null && previous.LeaseExpiresAt > time.Value && request.WriterToken != Guid.Empty && previous.Token != request.WriterToken)
                return Result<MetricsStorageState>.Failure("writer-conflict");
            var next = (previous ?? new MetricsStorageState { Id = MetricsStorageIdentity.RunStateId(node.RunId), Kind = MetricsStorageStateKind.RunWriter }) with
            {
                Generation = global.Value.Generation, WriterRunId = node.RunId, NodeId = node.NodeId,
                Token = request.WriterToken != Guid.Empty ? request.WriterToken : previous?.Token ?? Guid.NewGuid(),
                LastClearId = global.Value.LastClearId, ClearedAt = global.Value.ClearedAt,
                LastSeenAt = time.Value, LeaseExpiresAt = checked(time.Value + (long)options.WriterLeaseDuration.TotalMilliseconds),
                ProcessStartedAt = node.ProcessStartedUtc.ToUnixTimeMilliseconds(),
                KeepUntil = checked(time.Value + (long)options.Retention.TotalMilliseconds),
                ReferencedExpiresAt = previous?.Generation == global.Value.Generation ? previous.ReferencedExpiresAt : 0,
                ConcurrencyVersion = Guid.NewGuid()
            };

            next = next with { MetadataJson = MetricsHealthMetadata.WriteRun(node, next, request.HealthReport, options.MaximumRecordBytes) };
            var exchanged = await store.CompareExchangeStateAsync(next, previous?.ConcurrencyVersion, cancellationToken).ConfigureAwait(false);
            if (!exchanged.IsSuccess) return Result<MetricsStorageState>.Failure(exchanged);
            if (!exchanged.Value) continue;
            var confirmed = await store.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, cancellationToken).ConfigureAwait(false);
            if (!confirmed.IsSuccess) return Result<MetricsStorageState>.Failure(confirmed);
            if (confirmed.Value?.Generation == next.Generation) return Result<MetricsStorageState>.Success(next);
        }

        return Result<MetricsStorageState>.Failure("metrics-state-busy");
    }

    /// <summary>Claims, renews, or releases a resource using its captured authority.</summary>
    /// <example><code>var lease = await protocol.LeaseAsync(request, token);</code></example>
    public async Task<Result<MetricsResourceLeaseResult>> LeaseAsync(MetricsResourceLeaseRequest request, CancellationToken cancellationToken = default)
    {
        if (!ValidNode(request.Collector) || !MetricsStorageIdentity.IsKey(request.ResourceId) || string.IsNullOrEmpty(request.Feature) || request.Feature.Length > 64
            || request.Token == Guid.Empty || !Enum.IsDefined(request.Action) || request.Duration <= TimeSpan.Zero || request.Duration > options.ResourceLeaseDuration)
            return Result<MetricsResourceLeaseResult>.Failure("invalid-resource-lease");
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var time = await store.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
            if (!time.IsSuccess) return Result<MetricsResourceLeaseResult>.Failure(time);
            var admitted = await this.ValidateWriterAsync(request.Collector.RunId, request.WriterToken, request.Generation, time.Value, cancellationToken).ConfigureAwait(false);
            if (!admitted.IsSuccess) return Result<MetricsResourceLeaseResult>.Failure(admitted);
            if (admitted.Value.NodeId != request.Collector.NodeId) return Result<MetricsResourceLeaseResult>.Failure("collector-node-mismatch");
            var read = await store.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(request.ResourceId), cancellationToken).ConfigureAwait(false);
            if (!read.IsSuccess) return Result<MetricsResourceLeaseResult>.Failure(read);
            var previous = read.Value;
            if (previous is not null && previous.Feature != request.Feature) return Result<MetricsResourceLeaseResult>.Failure("resource-identity-conflict");
            var exact = previous is not null && previous.Generation == request.Generation && previous.WriterRunId == request.Collector.RunId
                && previous.Token == request.Token && previous.Fence == request.Fence && previous.LeaseExpiresAt > time.Value;
            if (request.Action != MetricsResourceLeaseAction.Acquire && !exact)
                return Result<MetricsResourceLeaseResult>.Success(new(false, previous, time.Value));
            if (request.Action == MetricsResourceLeaseAction.Acquire && previous?.Generation == request.Generation && previous.LeaseExpiresAt > time.Value)
                return Result<MetricsResourceLeaseResult>.Success(new(previous.WriterRunId == request.Collector.RunId && previous.Token == request.Token, previous, time.Value));
            var sameGeneration = previous?.Generation == request.Generation;
            var next = (previous ?? new MetricsStorageState { Id = MetricsStorageIdentity.ResourceStateId(request.ResourceId), Kind = MetricsStorageStateKind.ResourceLease }) with
            {
                Generation = request.Generation, ResourceId = request.ResourceId, Feature = request.Feature,
                WriterRunId = request.Collector.RunId, NodeId = request.Collector.NodeId, Token = request.Token,
                Fence = request.Action == MetricsResourceLeaseAction.Acquire ? checked((previous?.Fence ?? 0) + 1) : previous.Fence,
                LeaseExpiresAt = request.Action == MetricsResourceLeaseAction.Release ? time.Value : checked(time.Value + (long)request.Duration.TotalMilliseconds),
                LastSeenAt = time.Value, KeepUntil = checked(time.Value + (long)options.Retention.TotalMilliseconds),
                ReferencedExpiresAt = sameGeneration ? previous.ReferencedExpiresAt : 0,
                PendingRequestId = sameGeneration && previous.RequestExpiresAt > time.Value ? previous.PendingRequestId : null,
                RequestedAt = sameGeneration && previous.RequestExpiresAt > time.Value ? previous.RequestedAt : null,
                RequestExpiresAt = sameGeneration && previous.RequestExpiresAt > time.Value ? previous.RequestExpiresAt : null,
                CompletedRequestId = sameGeneration ? previous.CompletedRequestId : null,
                CompletedRequestAt = sameGeneration ? previous.CompletedRequestAt : null,
                ConcurrencyVersion = Guid.NewGuid()
            };

            next = next with
            {
                MetadataJson = request.Action == MetricsResourceLeaseAction.Renew
                    ? MetricsHealthMetadata.WriteResource(next, request.HealthReport, options.MaximumRecordBytes) : "{}"
            };
            var exchanged = await store.CompareExchangeStateAsync(next, previous?.ConcurrencyVersion, cancellationToken).ConfigureAwait(false);
            if (!exchanged.IsSuccess) return Result<MetricsResourceLeaseResult>.Failure(exchanged);
            if (exchanged.Value) return Result<MetricsResourceLeaseResult>.Success(new(request.Action != MetricsResourceLeaseAction.Release, next, time.Value));
        }

        return Result<MetricsResourceLeaseResult>.Failure("metrics-state-busy");
    }

    /// <summary>Coalesces a request in the existing resource row without requiring Broadcasting or Jobs.</summary>
    /// <example><code>var acceptedId = await protocol.RequestCollectionAsync(request, token);</code></example>
    public async Task<Result<Guid>> RequestCollectionAsync(MetricsResourceCollectionRequest request, CancellationToken cancellationToken = default)
    {
        if (!MetricsStorageIdentity.IsKey(request.ResourceId) || request.RequestId == Guid.Empty || request.Lifetime <= TimeSpan.Zero || request.Lifetime > TimeSpan.FromSeconds(60)
            || request.Feature is { Length: 0 or > 64 })
            return Result<Guid>.Failure("invalid-collection-request");
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var global = await store.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, cancellationToken).ConfigureAwait(false);
            if (!global.IsSuccess) return Result<Guid>.Failure(global);
            if (global.Value?.Generation != request.Generation) return Result<Guid>.Failure("stale-fence");
            var time = await store.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
            if (!time.IsSuccess) return Result<Guid>.Failure(time);
            var read = await store.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(request.ResourceId), cancellationToken).ConfigureAwait(false);
            if (!read.IsSuccess) return Result<Guid>.Failure(read);
            var previous = read.Value;
            if (previous is null || request.Feature is not null && !IsActive(previous, request.ResourceId, request.Feature, request.Generation, time.Value))
                return Result<Guid>.Failure("resource-unavailable");
            if (previous.Generation == request.Generation && previous.CompletedRequestId == request.RequestId) return Result<Guid>.Success(request.RequestId);
            if (previous.Generation == request.Generation && previous.PendingRequestId is { } pending && previous.RequestExpiresAt > time.Value) return Result<Guid>.Success(pending);
            var next = previous with
            {
                Generation = request.Generation, PendingRequestId = request.RequestId, RequestedAt = time.Value,
                MetadataJson = previous.Generation == request.Generation ? previous.MetadataJson : "{}",
                WriterRunId = previous.Generation == request.Generation ? previous.WriterRunId : Guid.Empty,
                NodeId = previous.Generation == request.Generation ? previous.NodeId : string.Empty,
                Token = previous.Generation == request.Generation ? previous.Token : Guid.Empty,
                LeaseExpiresAt = previous.Generation == request.Generation ? previous.LeaseExpiresAt : 0,
                ReferencedExpiresAt = previous.Generation == request.Generation ? previous.ReferencedExpiresAt : 0,
                CompletedRequestId = previous.Generation == request.Generation ? previous.CompletedRequestId : null,
                CompletedRequestAt = previous.Generation == request.Generation ? previous.CompletedRequestAt : null,
                RequestExpiresAt = checked(time.Value + (long)request.Lifetime.TotalMilliseconds),
                KeepUntil = Math.Max(previous.KeepUntil, checked(time.Value + (long)options.Retention.TotalMilliseconds)), ConcurrencyVersion = Guid.NewGuid()
            };

            var exchanged = await store.CompareExchangeStateAsync(next, previous.ConcurrencyVersion, cancellationToken).ConfigureAwait(false);
            if (!exchanged.IsSuccess) return Result<Guid>.Failure(exchanged);
            if (exchanged.Value) return Result<Guid>.Success(request.RequestId);
        }

        return Result<Guid>.Failure("metrics-state-busy");
    }

    /// <summary>Advances the durable application fence once and reconciles the initiating writer.</summary>
    /// <example><code>var cleared = await protocol.ClearAsync(request, token);</code></example>
    public async Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default)
    {
        if (request.ClearId == Guid.Empty) return Result<MetricsStorageState>.Failure("invalid-clear-id");
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var read = await store.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, cancellationToken).ConfigureAwait(false);
            if (!read.IsSuccess) return Result<MetricsStorageState>.Failure(read);
            var global = read.Value;
            if (global is null) return Result<MetricsStorageState>.Failure("stale-fence");
            var writer = await store.ReadStateAsync(MetricsStorageIdentity.RunStateId(request.WriterRunId), cancellationToken).ConfigureAwait(false);
            if (!writer.IsSuccess) return Result<MetricsStorageState>.Failure(writer);
            if (writer.Value is null || request.WriterToken == Guid.Empty || writer.Value.Token != request.WriterToken) return Result<MetricsStorageState>.Failure("stale-fence");
            var receipts = JsonSerializer.Deserialize<Dictionary<Guid, ClearReceipt>>(global.MetadataJson) ?? [];
            if (!receipts.ContainsKey(request.ClearId))
            {
                if (global.Generation != request.Generation) return Result<MetricsStorageState>.Failure("stale-fence");
                var time = await store.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
                if (!time.IsSuccess) return Result<MetricsStorageState>.Failure(time);
                if (writer.Value.LeaseExpiresAt <= time.Value || writer.Value.Generation != global.Generation) return Result<MetricsStorageState>.Failure("stale-fence");
                foreach (var expired in receipts.Where(pair => pair.Value.ExpiresAt <= time.Value).Select(pair => pair.Key).ToArray()) receipts.Remove(expired);
                receipts[request.ClearId] = new(checked(global.Generation + 1), checked(time.Value + (long)options.Retention.TotalMilliseconds));
                var next = global with { Generation = checked(global.Generation + 1), LastClearId = request.ClearId, ClearedAt = time.Value,
                    MetadataJson = JsonSerializer.Serialize(receipts), ConcurrencyVersion = Guid.NewGuid() };

                if (MetricsStorageRecord.HeaderBytes + (next.MetadataBytes * 2L) > options.MaximumRecordBytes) return Result<MetricsStorageState>.Failure("metrics-state-capacity");
                var exchanged = await store.CompareExchangeStateAsync(next, global.ConcurrencyVersion, cancellationToken).ConfigureAwait(false);
                if (!exchanged.IsSuccess) return Result<MetricsStorageState>.Failure(exchanged);
                if (!exchanged.Value) continue;
            }

            var node = JsonSerializer.Deserialize<NodeRun>(writer.Value.MetadataJson);
            return await this.OpenAsync(new(request.WriterRunId, node, request.WriterToken), cancellationToken).ConfigureAwait(false);
        }

        return Result<MetricsStorageState>.Failure("metrics-state-busy");
    }

    /// <summary>Checks an exact process admission without modifying another writer.</summary>
    /// <example><code>var valid = await protocol.ValidateWriterAsync(runId, token, generation, now, cancellationToken);</code></example>
    public async Task<Result<MetricsStorageState>> ValidateWriterAsync(Guid runId, Guid writerToken, long generation, long now, CancellationToken cancellationToken = default)
    {
        var global = await store.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, cancellationToken).ConfigureAwait(false);
        if (!global.IsSuccess) return Result<MetricsStorageState>.Failure(global);
        if (global.Value?.Generation != generation) return Result<MetricsStorageState>.Failure("stale-fence");
        var writer = await store.ReadStateAsync(MetricsStorageIdentity.RunStateId(runId), cancellationToken).ConfigureAwait(false);
        if (!writer.IsSuccess) return writer;
        if (writerToken == Guid.Empty || writer.Value?.Generation != generation || writer.Value.Token != writerToken || writer.Value.LeaseExpiresAt <= now)
            return Result<MetricsStorageState>.Failure("stale-fence");
        return writer;
    }

    internal static bool IsActive(MetricsStorageState lease, string resourceId, string feature, long generation, long now) =>
        lease is { Kind: MetricsStorageStateKind.ResourceLease, Fence: > 0 } && lease.ResourceId == resourceId && lease.Feature == feature
        && lease.Generation == generation && lease.WriterRunId != Guid.Empty && lease.Token != Guid.Empty && lease.LeaseExpiresAt > now;

    private async Task<Result<MetricsStorageState>> GlobalAsync(CancellationToken token)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var read = await store.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, token).ConfigureAwait(false);
            if (!read.IsSuccess) return read;
            if (read.Value is not null) return read.Value.SchemaVersion == 2 ? read : Result<MetricsStorageState>.Failure("unsupported-metrics-schema");
            var next = new MetricsStorageState();
            var exchanged = await store.CompareExchangeStateAsync(next, null, token).ConfigureAwait(false);
            if (!exchanged.IsSuccess) return Result<MetricsStorageState>.Failure(exchanged);
            if (exchanged.Value) return Result<MetricsStorageState>.Success(next);
        }

        return Result<MetricsStorageState>.Failure("metrics-state-busy");
    }

    private static bool ValidNode(NodeRun node)
    {
        if (node is null || node.RunId == Guid.Empty || node.ProcessId <= 0 || node.ProcessStartedUtc.Offset != TimeSpan.Zero
            || node.HostName is null || node.HostName.Length > 128 || node.DisplayName is null || node.DisplayName.Length > 128 || node.ApplicationVersion is null || node.ApplicationVersion.Length > 128) return false;
        try { return NodeIdentityProvider.Normalize(node.NodeId) == node.NodeId; }
        catch (ArgumentException) { return false; }
    }

    private sealed record ClearReceipt(long Generation, long ExpiresAt);

}
