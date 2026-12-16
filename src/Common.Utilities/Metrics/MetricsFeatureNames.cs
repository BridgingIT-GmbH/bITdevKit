// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Maps normalized instrument families to the feature keys shared by recording and dashboard queries.</summary>
/// <example><code>var feature = MetricsFeatureNames.Resolve("bdk_messages_send");</code></example>
public static class MetricsFeatureNames
{
    private static readonly Dictionary<string, string> Families = new(StringComparer.Ordinal)
    {
        ["metrics"] = "metrics",
        ["messages"] = "messaging",
        ["messaging"] = "messaging",
        ["domainevents"] = "domain",
        ["requester"] = "requester",
        ["notifier"] = "notifier",
        ["queueing"] = "queueing",
        ["certificates"] = "certificates",
        ["secrets"] = "secrets",
        ["httpclients"] = "httpclients",
        ["access_tokens"] = "access_tokens",
        ["broadcasting"] = "broadcasting",
        ["repositories"] = "repositories",
        ["activeentity"] = "activeentity",
        ["jobscheduling"] = "jobscheduling",
        ["jobs"] = "jobs",
        ["orchestrations"] = "orchestrations",
        ["composition"] = "composition",
        ["blobstorage"] = "blobstorage",
        ["filestorage"] = "filestorage",
        ["documentstorage"] = "documentstorage",
        ["storagepermalinks"] = "storagepermalinks"
    };

    /// <summary>Gets the fixed recording slots, including HTTP completions and one bucket for custom instruments.</summary>
    /// <example><code>var features = MetricsFeatureNames.RecordingFeatures;</code></example>
    public static IReadOnlyList<string> RecordingFeatures { get; } = Array.AsReadOnly(Families.Values
        .Where(feature => feature != "metrics")
        .Append("http").Append("custom").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());

    /// <summary>Returns the dashboard feature key, or null for an unrecognized instrument family.</summary>
    /// <example><code>var feature = MetricsFeatureNames.Resolve(Metrics.NormalizeName("JobScheduling.Execute"));</code></example>
    public static string Resolve(string normalizedName)
    {
        const string prefix = "bdk_";
        if (normalizedName is null || !normalizedName.StartsWith(prefix, StringComparison.Ordinal)) return null;

        var suffix = normalizedName.AsSpan(prefix.Length);
        if (suffix.StartsWith("access_tokens_", StringComparison.Ordinal)) return "access_tokens";

        var end = suffix.IndexOf('_');
        return end > 0 && Families.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(suffix[..end], out var feature)
            ? feature
            : null;
    }
}
