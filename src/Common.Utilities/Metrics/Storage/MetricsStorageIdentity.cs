// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Globalization;
using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>Creates stable identities and validates bounded query envelopes.</summary>
/// <example><code>var key = MetricsStorageIdentity.Hash("documents", "orders");</code></example>
public static class MetricsStorageIdentity
{
    /// <summary>Gets the application-wide clear and schema row key.</summary>
    /// <example><code>var global = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, token);</code></example>
    public static string GlobalStateId { get; } = Hash("metrics", "global");

    /// <summary>Identifies one independent process writer without using a singleton fence.</summary>
    /// <example><code>var key = MetricsStorageIdentity.RunStateId(current.RunId);</code></example>
    public static string RunStateId(Guid runId) => Hash("metrics", "run", runId.ToString("N"));

    /// <summary>Identifies one shared physical resource independently of its collector.</summary>
    /// <example><code>var key = MetricsStorageIdentity.ResourceStateId(resource);</code></example>
    public static string ResourceStateId(string resourceId) => Hash("metrics", "resource", resourceId);

    /// <summary>Separates owner contributions while continuing a resource stream across collectors.</summary>
    /// <example><code>var stream = MetricsStorageIdentity.OwnedStream(rawStream, owner);</code></example>
    public static string OwnedStream(string stream, MetricsOwner owner) => Hash("owned_stream", stream, owner.Key);

    /// <summary>Derives the seek key of an aligned summary tier from the already owned stream.</summary>
    /// <example><code>var minuteKey = MetricsStorageIdentity.SummaryStreamKey(stream, 60);</code></example>
    public static string SummaryStreamKey(string stream, int seconds) =>
        Hash("summary_v1", stream, seconds.ToString(CultureInfo.InvariantCulture));

    /// <summary>Keeps retries idempotent and isolates independent collector epochs within the same bucket.</summary>
    /// <example><code>var id = MetricsStorageIdentity.SummaryId(record, minuteKey, start);</code></example>
    public static string SummaryId(MetricsStorageRecord record, string stream, long start) =>
        Hash(stream, record.Generation.ToString(CultureInfo.InvariantCulture), record.CollectedByRunId.ToString("N"),
            record.ResourceLeaseFence.ToString(CultureInfo.InvariantCulture), record.CollectionVersion.ToString(CultureInfo.InvariantCulture),
            start.ToString(CultureInfo.InvariantCulture));

    /// <summary>Binds a checkpoint page to its complete ownership selection.</summary>
    /// <example><code>var binding = MetricsStorageIdentity.CheckpointBinding(query);</code></example>
    public static string CheckpointBinding(MetricsCheckpointQuery query) => Hash(query.Generation.ToString(CultureInfo.InvariantCulture), query.SourceKey,
        query.OwnershipKind?.ToString(), query.NodeId, query.RunId?.ToString("N"), query.ResourceId);

    /// <summary>Binds a metadata continuation to its exact catalog filters.</summary>
    /// <example><code>var binding = MetricsStorageIdentity.StateBinding(query);</code></example>
    public static string StateBinding(MetricsStateQuery query) => Hash("state_catalog", query.Kind.ToString(), query.NodeId, query.Feature);

    /// <summary>Encodes one bounded metadata continuation.</summary>
    /// <example><code>var cursor = MetricsStorageIdentity.EncodeStateCursor(query, row);</code></example>
    public static string EncodeStateCursor(MetricsStateQuery query, MetricsStorageState row) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new MetricsStateCursor(StateBinding(query), row.CatalogKey, row.Id)));

    /// <summary>Validates an opaque metadata cursor before seeking an index.</summary>
    /// <example><code>var cursor = MetricsStorageIdentity.DecodeStateCursor(query);</code></example>
    public static MetricsStateCursor DecodeStateCursor(MetricsStateQuery query)
    {
        if (query.Cursor is null) return null;
        if (query.Cursor.Length > 2048) throw new ArgumentException("Invalid metadata cursor.");
        try
        {
            var value = JsonSerializer.Deserialize<MetricsStateCursor>(Convert.FromBase64String(query.Cursor));
            if (value is null || value.Binding != StateBinding(query) || value.CatalogKey is null || value.CatalogKey.Length > 256 || !IsKey(value.Id)) throw new ArgumentException("Invalid metadata cursor binding.");
            return value;
        }
        catch (Exception exception) when (exception is FormatException or JsonException) { throw new ArgumentException("Invalid metadata cursor.", exception); }
    }

    /// <summary>Hashes invariant length-prefixed components without exposing source values.</summary>
    /// <example><code>var stream = MetricsStorageIdentity.Hash(source, feature, scope);</code></example>
    public static string Hash(params string[] values)
    {
        var length = 0;
        foreach (var value in values)
        {
            if (value is null) { length = checked(length + 3); continue; }

            var digits = 1;
            for (var remaining = value.Length; remaining >= 10; remaining /= 10) digits++;
            length = checked(length + digits + 1 + Encoding.UTF8.GetByteCount(value));
        }

        var rented = (byte[])null;
        var canonical = length <= 1024 ? stackalloc byte[length] : (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            var position = 0;
            foreach (var value in values)
            {
                if (value is null)
                {
                    "-1:"u8.CopyTo(canonical[position..]); position += 3;
                    continue;
                }

                Utf8Formatter.TryFormat(value.Length, canonical[position..], out var written);
                position += written;
                canonical[position++] = (byte)':';
                position += Encoding.UTF8.GetBytes(value.AsSpan(), canonical[position..]);
            }

            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(canonical, digest);
            return Convert.ToHexStringLower(digest);
        }
        finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
    }

    /// <summary>Creates the single checkpoint identity for a stream and generation.</summary>
    /// <example><code>var id = MetricsStorageIdentity.CheckpointId(generation, stream);</code></example>
    public static string CheckpointId(long generation, string stream) => Hash(generation.ToString(CultureInfo.InvariantCulture), "checkpoint", stream);

    /// <summary>Checks an immutable envelope before queue admission or a provider transaction.</summary>
    /// <example><code>var valid = MetricsStorageIdentity.IsValid(record, options);</code></example>
    public static bool IsValid(MetricsStorageRecord record, MetricsStorageOptions options)
    {
        if (record is null || record.CollectedByRunId == Guid.Empty || record.CollectedByRunId != record.WriterRunId || !ValidNodeId(record.CollectedByNodeId)
            || record.CollectionVersion < 0 || record.CollectionRequestId == Guid.Empty) return false;
        var owner = new MetricsOwner(record.OwnershipKind, record.NodeId, record.RunId, record.ResourceId);
        if (!owner.IsValid() || record.OwnerKey != owner.Key) return false;
        if (record.OwnershipKind == MetricsOwnershipKind.NodeRun && (record.RunId != record.WriterRunId || record.NodeId != record.CollectedByNodeId
            || record.NodeKey != Hash("node", record.NodeId) || record.ResourceLeaseToken != Guid.Empty || record.ResourceLeaseFence != 0 || record.CollectionRequestId is not null)) return false;
        if (record.OwnershipKind == MetricsOwnershipKind.SharedResource && (record.NodeKey != string.Empty || record.ResourceLeaseToken == Guid.Empty || record.ResourceLeaseFence < 1)) return false;
        if (record is null || !IsKey(record.Id) || !IsKey(record.StreamKey) || record.Generation < 1 || record.WriterRunId == Guid.Empty || record.CaptureSequence < 0 || !Enum.IsDefined(record.Kind) || !Enum.IsDefined(record.ScopeKind) || record.PayloadVersion != 1 || string.IsNullOrEmpty(record.SourceKey) || record.SourceKey.Length > 128 || record.SourceKey.Any(c => c is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '_') || string.IsNullOrEmpty(record.Feature) || record.Feature.Length > 64 || record.MetricName is null || record.MetricName.Length > 256 || !OptionalKey(record.PhysicalSourceKey) || !OptionalKey(record.ClientKey) || !OptionalKey(record.ScopeKey) || record.ExpiresAt <= record.ObservedAt || record.PayloadJson is null || record.AccountedBytes > options.MaximumRecordBytes)
            return false;
        if (record.Kind == MetricsStorageRecordKind.Checkpoint && record.Id != CheckpointId(record.Generation, record.StreamKey)) return false;
        if (record.PayloadBytes != Encoding.UTF8.GetByteCount(record.PayloadJson)) return false;
        try
        {
            _ = DateTimeOffset.FromUnixTimeMilliseconds(record.ObservedAt);
            _ = DateTimeOffset.FromUnixTimeMilliseconds(record.ExpiresAt);
            using var json = JsonDocument.Parse(record.PayloadJson);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentOutOfRangeException) { return false; }
    }

    /// <summary>Checks a canonical SHA-256 hexadecimal identity.</summary>
    /// <example><code>var valid = MetricsStorageIdentity.IsKey(stream);</code></example>
    public static bool IsKey(string value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Validates an immutable coordination row without querying measurement data.</summary>
    /// <example><code>var valid = MetricsStorageIdentity.IsValidState(next, options);</code></example>
    public static bool IsValidState(MetricsStorageState row, MetricsStorageOptions options)
    {
        if (row is null || !IsKey(row.Id) || !Enum.IsDefined(row.Kind) || row.SchemaVersion != 2 || row.Generation < 1 || row.ConcurrencyVersion == Guid.Empty
            || row.MetadataJson is null || MetricsStorageRecord.HeaderBytes + (row.MetadataBytes * 2L) > options.MaximumRecordBytes || row.CatalogKey.Length > 256 || row.KeepUntil < 0 || row.LastSeenAt < 0) return false;
        try
        {
            using var json = JsonDocument.Parse(row.MetadataJson);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return false;
            return row.Kind switch
            {
                MetricsStorageStateKind.Global => row.Id == GlobalStateId && row.WriterRunId == Guid.Empty && row.Token == Guid.Empty && row.NodeId == string.Empty && row.ResourceId == string.Empty,
                MetricsStorageStateKind.RunWriter => row.WriterRunId != Guid.Empty && row.Id == RunStateId(row.WriterRunId) && row.Token != Guid.Empty && ValidNodeId(row.NodeId)
                    && JsonSerializer.Deserialize<NodeRun>(row.MetadataJson) is { } node && node.NodeId == row.NodeId && node.RunId == row.WriterRunId,
                MetricsStorageStateKind.ResourceLease => IsKey(row.ResourceId) && row.Id == ResourceStateId(row.ResourceId) && !string.IsNullOrEmpty(row.Feature) && row.Feature.Length <= 64
                    && (row.WriterRunId == Guid.Empty ? row.Token == Guid.Empty && row.LeaseExpiresAt == 0 : row.Token != Guid.Empty && row.Fence > 0 && ValidNodeId(row.NodeId)),
                _ => false
            };
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException) { return false; }
    }

    /// <summary>Validates complete checkpoint selectors before choosing an index.</summary>
    /// <example><code>if (!MetricsStorageIdentity.IsValidQuery(query, options)) return Result.Failure("invalid-query");</code></example>
    public static bool IsValidQuery(MetricsCheckpointQuery query, MetricsStorageOptions options) => query is not null && query.Generation > 0 && query.Take > 0 && query.Take <= options.ReadPageSize
        && !string.IsNullOrEmpty(query.SourceKey) && query.SourceKey.Length <= 128 && (query.OwnershipKind is null || Enum.IsDefined(query.OwnershipKind.Value))
        && (query.NodeId is null || ValidNodeId(query.NodeId)) && query.RunId != Guid.Empty && (query.ResourceId is null || IsKey(query.ResourceId))
        && !(query.OwnershipKind == MetricsOwnershipKind.SharedResource && (query.NodeId is not null || query.RunId is not null))
        && !(query.ResourceId is not null && (query.NodeId is not null || query.RunId is not null || query.OwnershipKind == MetricsOwnershipKind.NodeRun));

    /// <summary>Validates a bounded metadata catalog query.</summary>
    /// <example><code>var valid = MetricsStorageIdentity.IsValidQuery(query, options);</code></example>
    public static bool IsValidQuery(MetricsStateQuery query, MetricsStorageOptions options) => query is not null && query.Kind is MetricsStorageStateKind.RunWriter or MetricsStorageStateKind.ResourceLease
        && query.Take > 0 && query.Take <= options.NodePageSize && (query.NodeId is null || query.Kind == MetricsStorageStateKind.RunWriter && ValidNodeId(query.NodeId))
        && (query.Feature is null || query.Kind == MetricsStorageStateKind.ResourceLease && query.Feature.Length is > 0 and <= 64);

    /// <summary>Gets the most selective checkpoint index category without mixing resource and node owners.</summary>
    /// <example><code>var selector = MetricsStorageIdentity.CheckpointSelector(query);</code></example>
    public static string CheckpointSelector(MetricsCheckpointQuery query) => query.ResourceId is not null ? "resource:" + query.ResourceId
        : query.RunId is { } run ? "run:" + run.ToString("N") : query.NodeId is not null ? "node:" + Hash("node", query.NodeId)
        : query.OwnershipKind is { } kind ? "kind:" + ((int)kind).ToString(CultureInfo.InvariantCulture) : string.Empty;

    /// <summary>Enumerates the fixed number of checkpoint index entries for one owner.</summary>
    /// <example><code>foreach (var key in MetricsStorageIdentity.CheckpointSelectors(record)) AddIndex(key);</code></example>
    public static IEnumerable<string> CheckpointSelectors(MetricsStorageRecord record)
    {
        yield return "kind:" + ((int)record.OwnershipKind).ToString(CultureInfo.InvariantCulture);
        if (record.OwnershipKind == MetricsOwnershipKind.SharedResource) yield return "resource:" + record.ResourceId;
        else
        {
            yield return "node:" + record.NodeKey;
            yield return "run:" + record.RunId.ToString("N");
        }
    }

    /// <summary>Encodes a query-bound continuation without provider objects.</summary>
    /// <example><code>var cursor = MetricsStorageIdentity.EncodeCursor(binding, record);</code></example>
    public static string EncodeCursor(string binding, MetricsStorageRecord record) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new MetricsStorageCursor(binding, record.StreamKey, record.ObservedAt, record.Id)));

    /// <summary>Decodes a cursor only for its original exact query and generation.</summary>
    /// <example><code>var cursor = MetricsStorageIdentity.DecodeCursor(value, binding);</code></example>
    public static MetricsStorageCursor DecodeCursor(string value, string binding)
    {
        if (value is null) return null;
        if (value.Length > 1024) throw new ArgumentException("Invalid metrics cursor.");
        try
        {
            var cursor = JsonSerializer.Deserialize<MetricsStorageCursor>(Convert.FromBase64String(value));
            if (cursor is null || cursor.Binding != binding || !IsKey(cursor.StreamKey) || !IsKey(cursor.Id)) throw new ArgumentException("Invalid metrics cursor binding.");
            _ = DateTimeOffset.FromUnixTimeMilliseconds(cursor.ObservedAt);
            return cursor;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentOutOfRangeException) { throw new ArgumentException("Invalid metrics cursor.", exception); }
    }

    /// <summary>Creates a portable exact query binding.</summary>
    /// <example><code>var binding = MetricsStorageIdentity.Binding(generation, source);</code></example>
    public static string Binding(long generation, string selector, long? from = null, long? to = null) => Hash(generation.ToString(CultureInfo.InvariantCulture), selector, from?.ToString(CultureInfo.InvariantCulture), to?.ToString(CultureInfo.InvariantCulture));

    private static bool OptionalKey(string value) => value is not null && (value.Length == 0 || IsKey(value));

    private static bool ValidNodeId(string value)
    {
        try { return value is not null && NodeIdentityProvider.Normalize(value) == value; }
        catch (ArgumentException) { return false; }
    }
}

/// <summary>Contains validated scalar keyset continuation fields.</summary>
/// <param name="Binding">The original query hash.</param>
/// <param name="StreamKey">The last examined stream.</param>
/// <param name="ObservedAt">The last examined observation time.</param>
/// <param name="Id">The last examined identity.</param>
/// <example><code>var cursor = MetricsStorageIdentity.DecodeCursor(encoded, binding);</code></example>
public sealed record MetricsStorageCursor(string Binding, string StreamKey, long ObservedAt, string Id);
