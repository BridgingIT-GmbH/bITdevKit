// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Runtime.CompilerServices;
using System.Text.Json;

/// <summary>Exports and restores one existing in-process aggregation owner without backend I/O.</summary>
/// <example><code>registry.Register(source);</code></example>
public interface IMetricsStorageSource
{
    /// <summary>Gets the stable source identity.</summary>
    /// <example><code>var key = source.SourceKey;</code></example>
    string SourceKey { get; }

    /// <summary>Captures completed local observations without advancing export cursors.</summary>
    /// <example><code>var pending = source.Capture(clock.GetUtcNow());</code></example>
    IReadOnlyList<MetricsStorageObservation> Capture(DateTimeOffset now);

    /// <summary>Decodes retained observations for an isolated read projection; recording never hydrates another run.</summary>
    /// <example><code>source.Restore(records);</code></example>
    void Restore(IReadOnlyList<MetricsStorageRecord> records);

    /// <summary>Acknowledges admitted or explicitly reported lost observations.</summary>
    /// <example><code>source.CompleteCapture(observations);</code></example>
    void CompleteCapture(IReadOnlyList<MetricsStorageObservation> observations);

    /// <summary>Resets retained aggregates and history while preserving actual active work.</summary>
    /// <example><code>source.Reset();</code></example>
    void Reset();
}

/// <summary>Contains one completed source-owned observation before generation stamping.</summary>
/// <param name="StreamKey">The exact stable stream identity.</param>
/// <param name="Feature">The DevKit feature name.</param>
/// <param name="Kind">The checkpoint or history purpose.</param>
/// <param name="ObservedAtUtc">The actual observation time.</param>
/// <param name="PayloadJson">The versioned typed payload.</param>
/// <param name="MetricName">The optional instrument name.</param>
/// <param name="PhysicalSourceKey">The opaque physical source.</param>
/// <param name="ClientKey">The opaque registered client.</param>
/// <param name="ScopeKind">The existing selector kind.</param>
/// <param name="ScopeKey">The opaque selector identity.</param>
/// <param name="Owner">The explicit owner, otherwise the current process.</param>
/// <param name="ResourceLeaseToken">The resource authority captured with the observation.</param>
/// <param name="ResourceLeaseFence">The captured increasing resource fence.</param>
/// <param name="CollectionRequestId">The optional on-demand request acknowledged by this publication.</param>
/// <param name="CapturedCollectionVersion">The collection epoch captured with a completed history point.</param>
/// <param name="CapturedGeneration">The generation captured with shared measurement admission.</param>
/// <example><code>var point = MetricsStorageObservation.Create("system_metrics", "runtime", "dotnet", at, sample);</code></example>
public sealed record MetricsStorageObservation(string StreamKey, string Feature, MetricsStorageRecordKind Kind, DateTimeOffset ObservedAtUtc, string PayloadJson,
    string MetricName = "", string PhysicalSourceKey = "", string ClientKey = "", MetricsStorageScopeKind ScopeKind = MetricsStorageScopeKind.Feature, string ScopeKey = "", MetricsOwner Owner = null, Guid ResourceLeaseToken = default, long ResourceLeaseFence = 0, Guid? CollectionRequestId = null, long? CapturedGeneration = null, long? CapturedCollectionVersion = null)
{
    /// <summary>Serializes a source-owned payload and creates a stable stream.</summary>
    /// <example><code>var point = MetricsStorageObservation.Create(source, "runtime", "dotnet", at, sample);</code></example>
    public static MetricsStorageObservation Create<T>(string source, string stream, string feature, DateTimeOffset at, T payload, MetricsStorageRecordKind kind = MetricsStorageRecordKind.History) =>
        new(MetricsStorageIdentity.Hash(source, feature, stream), feature, kind, at.ToUniversalTime(), JsonSerializer.Serialize(payload));
}

/// <summary>Adapts existing owners with bounded local export watermarks.</summary>
/// <param name="sourceKey">The stable source identity.</param>
/// <param name="capture">The local capture callback.</param>
/// <param name="restore">The local restoration callback.</param>
/// <param name="reset">The local reset callback.</param>
/// <example><code>var source = new MetricsStorageSource(key, Capture, Restore, Clear);</code></example>
public sealed class MetricsStorageSource(string sourceKey, Func<DateTimeOffset, IReadOnlyList<MetricsStorageObservation>> capture,
    Action<IReadOnlyList<MetricsStorageRecord>> restore, Action reset) : IMetricsStorageSource
{
    private readonly Dictionary<(string Owner, string Stream, MetricsStorageRecordKind Kind), (DateTimeOffset At, string Payload)> watermarks = [];
    // Reuse immutable owner identities without retaining owners after their observations are released.
    private readonly ConditionalWeakTable<MetricsOwner, string> ownerKeys = new();
    private readonly object gate = new();

    /// <inheritdoc />
    public string SourceKey => sourceKey;

    /// <summary>Returns the last acknowledged history time before a source serializes new points.</summary>
    /// <example><code>var after = source.GetHistoryWatermark(streamKey, owner);</code></example>
    public DateTimeOffset? GetHistoryWatermark(string streamKey, MetricsOwner owner = null)
    {
        lock (this.gate)
            return this.watermarks.TryGetValue((this.GetOwnerKey(owner), streamKey, MetricsStorageRecordKind.History), out var value) ? value.At : null;
    }

    /// <summary>Discards export cursors for streams evicted by a bounded source.</summary>
    /// <example><code>source.RetainStreams(activeOwnerStreams);</code></example>
    public void RetainStreams(IReadOnlySet<(string Owner, string Stream)> activeStreams)
    {
        ArgumentNullException.ThrowIfNull(activeStreams);
        lock (this.gate)
            foreach (var key in this.watermarks.Keys.Where(key => !activeStreams.Contains((key.Owner, key.Stream))).ToArray()) this.watermarks.Remove(key);
    }

    /// <inheritdoc />
    public IReadOnlyList<MetricsStorageObservation> Capture(DateTimeOffset now)
    {
        lock (this.gate)
            return capture(now).Where(item => !this.watermarks.TryGetValue((this.GetOwnerKey(item.Owner), item.StreamKey, item.Kind), out var last) ||
                (item.Kind == MetricsStorageRecordKind.History ? item.ObservedAtUtc > last.At : item.PayloadJson != last.Payload)).ToArray();
    }

    /// <inheritdoc />
    public void Restore(IReadOnlyList<MetricsStorageRecord> records)
    {
        lock (this.gate)
        {
            restore(records);
            foreach (var record in records)
            {
                var key = (record.OwnerKey, record.StreamKey, record.Kind); var at = DateTimeOffset.FromUnixTimeMilliseconds(record.ObservedAt);
                if (!this.watermarks.TryGetValue(key, out var previous) || at > previous.At) this.watermarks[key] = (at, record.PayloadJson);
            }
        }
    }

    /// <inheritdoc />
    public void CompleteCapture(IReadOnlyList<MetricsStorageObservation> observations)
    {
        lock (this.gate)
            foreach (var item in observations) this.watermarks[(this.GetOwnerKey(item.Owner), item.StreamKey, item.Kind)] = (item.ObservedAtUtc, item.PayloadJson);
    }

    /// <inheritdoc />
    public void Reset() { lock (this.gate) { reset(); this.watermarks.Clear(); } }

    private string GetOwnerKey(MetricsOwner owner) => owner is null ? string.Empty : this.ownerKeys.GetValue(owner, static value => value.Key);
}
