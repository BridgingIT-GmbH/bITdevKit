// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Attaches bounded optional evidence to an existing writer or lease. The root writer descriptor stays readable as a NodeRun.</summary>
/// <example><code>if (MetricsHealthMetadata.TryRead(row, out var report)) Show(report.Groups);</code></example>
public static class MetricsHealthMetadata
{
    private const int ReportLimit = 16 * 1024;
    private const string Property = "healthV1";
    private static readonly JsonSerializerOptions Options = new()
    {
        RespectRequiredConstructorParameters = true,
        Converters = { new TimestampConverter(), new DurationConverter() }
    };

    /// <summary>Writes an optional report only for the admitted run and clear generation.</summary>
    /// <example><code>var json = MetricsHealthMetadata.WriteRun(node, row, report, options.MaximumRecordBytes);</code></example>
    public static string WriteRun(NodeRun node, MetricsStorageState row, MetricsHealthReport report, int maximumBytes) =>
        Append(JsonSerializer.Serialize(node), row, report, maximumBytes);

    /// <summary>Encodes resource evidence only for the current collector and fence.</summary>
    /// <example><code>var json = MetricsHealthMetadata.WriteResource(row, report, options.MaximumRecordBytes);</code></example>
    public static string WriteResource(MetricsStorageState row, MetricsHealthReport report, int maximumBytes) =>
        Append("{}", row, report, maximumBytes);

    /// <summary>Checks identity, generation, public fields, and size before exposing a remote report.</summary>
    /// <example><code>var verified = MetricsHealthMetadata.TryRead(row, out var report);</code></example>
    public static bool TryRead(MetricsStorageState row, out MetricsHealthReport report)
    {
        report = null;
        if (row?.MetadataJson is null || row.MetadataJson.Length > ReportLimit + 8192) return false;
        try
        {
            using var json = JsonDocument.Parse(row.MetadataJson);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty(Property, out var value)
                || Encoding.UTF8.GetByteCount(value.GetRawText()) > ReportLimit) return false;
            if (value.ValueKind != JsonValueKind.Object) return false;
            var parsed = value.Deserialize<MetricsHealthReport>(Options);
            if (!Matches(row, parsed)) return false;
            report = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or OverflowException or FormatException)
        {
            return false;
        }
    }

    private static string Append(string root, MetricsStorageState row, MetricsHealthReport report, int maximumBytes)
    {
        if (!Matches(row, report)) return root;
        var payload = JsonSerializer.Serialize(report, Options);
        if (Encoding.UTF8.GetByteCount(payload) > ReportLimit) return root;

        var json = root[..^1] + (root.Length > 2 ? "," : "") + "\"" + Property + "\":" + payload + "}";
        return MetricsStorageRecord.HeaderBytes + 2L * Encoding.UTF8.GetByteCount(json) <= maximumBytes ? json : root;
    }

    private static bool Matches(MetricsStorageState row, MetricsHealthReport report)
    {
        if (report is null || row.WriterRunId != report.RunId || row.NodeId != report.NodeId || row.Generation != report.Generation ||
            row.Fence != report.Fence || report.StaleIntervalMultiplier <= 0 || report.ReportedAtUtc == default ||
            report.CaptureInterval <= TimeSpan.Zero || report.RenewalInterval <= TimeSpan.Zero || report.FlushInterval <= TimeSpan.Zero ||
            report.Generation <= 0 || report.RunId == Guid.Empty || report.Recordings is null || report.Recordings.Count > MetricsFeatureNames.RecordingFeatures.Count ||
            report.Groups is null || report.Groups.Count > 32) return false;

        if (row.Kind == MetricsStorageStateKind.ResourceLease)
        {
            if (row.ResourceId != report.ResourceId || report.Fence <= 0 || report.Recordings.Count != 0 || report.Writer is not null) return false;
        }
        else if (row.Kind != MetricsStorageStateKind.RunWriter || report.ResourceId is not null || report.Writer?.Status is not { } status ||
            status.Generation != report.Generation || report.Writer.FlushInterval != report.FlushInterval ||
            status.InFlight < 0 || status.InFlight > status.Pending || status.InFlightBytes < 0 || status.InFlightBytes > status.PendingBytes ||
            status.Dropped < 0 || status.Expired < 0 || status.Rejected < 0 || status.Evicted < 0 || status.FailureCount < 0 ||
            !Enum.IsDefined(status.Health) || status.Provider is not { Length: > 0 and <= 128 } ||
            !status.Provider.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '`') || !Reason(status.LastFailureReason) || !Reason(status.Failure) ||
            status.Restoration is not ("pending" or "ready" or "degraded" or "disabled" or "partial")) return false;

        return report.Groups.All(group => group?.Key is { } key && key.ResourceId == report.ResourceId && ValidName(key.Collector) &&
                ValidName(key.Group) && (group.Label is null || DatabaseMetricsDescriptor.IsLabel(group.Label)) && Reason(group.Reason)
                && group.EligibleAtUtc != default && group.Interval >= TimeSpan.Zero && Enum.IsDefined(group.State) && (group.Interval > TimeSpan.Zero || group.State is MetricsHealthState.Unavailable or MetricsHealthState.Paused))
            && report.Recordings.All(entry => entry is not null && MetricsFeatureNames.RecordingFeatures.Contains(entry.Feature)
                && Reason(entry.LastFailureReason) && Reason(entry.Failure) && entry.FailureCount >= 0);
    }

    private static bool ValidName(string name) => name is { Length: > 0 and <= 64 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool Reason(string reason) => reason is null or "unsupported" or "permission-denied" or "statistics-disabled" or "identity-unresolved"
        or "provider-unsupported" or "description-unavailable" or "baseline" or "busy" or "timeout" or "read-failed" or "definition-conflict"
        or "recording-failed" or "capture-failed" or "capture-timeout" or "flush-failed" or "flush-timeout" or "open-failed" or "open-timeout"
        or "sweep-failed" or "sweep-timeout" or "source-registration-failed" or "clear-uncertain";

    private sealed class TimestampConverter : JsonConverter<DateTimeOffset>
    {
        /// <summary>Reads a UTC timestamp in Unix milliseconds.</summary>
        /// <example><code>var result = converter.Read(ref reader, typeof(DateTimeOffset), options);</code></example>
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            DateTimeOffset.FromUnixTimeMilliseconds(reader.TokenType == JsonTokenType.Number ? reader.GetInt64() : throw new JsonException());

        /// <summary>Writes a UTC timestamp in Unix milliseconds.</summary>
        /// <example><code>converter.Write(writer, value, options);</code></example>
        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value.ToUnixTimeMilliseconds());
    }

    private sealed class DurationConverter : JsonConverter<TimeSpan>
    {
        /// <summary>Reads a schedule duration in milliseconds.</summary>
        /// <example><code>var result = converter.Read(ref reader, typeof(TimeSpan), options);</code></example>
        public override TimeSpan Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            TimeSpan.FromTicks(checked((reader.TokenType == JsonTokenType.Number ? reader.GetInt64() : throw new JsonException()) * TimeSpan.TicksPerMillisecond));

        /// <summary>Writes a schedule duration in milliseconds.</summary>
        /// <example><code>converter.Write(writer, value, options);</code></example>
        public override void Write(Utf8JsonWriter writer, TimeSpan value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value.Ticks / TimeSpan.TicksPerMillisecond);
    }
}
