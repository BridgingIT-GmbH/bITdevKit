// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using System.Text.Json;

/// <summary>Applies the chart transfer limit after JSON escaping and UTF-8 encoding, including labels and coverage.</summary>
/// <example><code>var body = DashboardIncidentPayload.Serialize(model, () => partial);</code></example>
public static class DashboardIncidentPayload
{
    private const int MaximumBytes = 4 * 1024 * 1024;

    /// <summary>Returns the original data when it fits, otherwise a bounded partial view with no truncated traces.</summary>
    /// <example><code>var data = DashboardIncidentPayload.Serialize(chart, () => new { complete = false });</code></example>
    public static byte[] Serialize(object chart, Func<object> limited)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(chart, JsonSerializerOptions.Web);
        if (bytes.Length <= MaximumBytes) return bytes;

        var fallback = JsonSerializer.SerializeToUtf8Bytes(limited(), JsonSerializerOptions.Web);
        if (fallback.Length > MaximumBytes) throw new InvalidOperationException("The partial history response exceeds the chart limit.");
        return fallback;
    }
}
