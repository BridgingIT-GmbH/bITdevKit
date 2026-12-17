// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using System.Text;

/// <summary>
/// Provides shared naming and timing helpers for runtime metrics.
/// </summary>
/// <example>
/// <code>
/// var series = DevKitMetrics.Series("bdk_requester_send", DevKitMetrics.NormalizeTypeName(typeof(CreateOrderCommand)));
/// var started = metricsService.StartTimestamp();
/// metricsService.AddCounter(series);
/// metricsService.AddUpDownCounter(Metrics.CurrentSeries(series), 1);
/// metricsService.RecordHistogramDuration(Metrics.DurationSeries(series), started);
/// </code>
/// </example>
public static class Metrics
{
    /// <summary>Gets the structured log key for DevKit metrics.</summary>
    /// <example><code>logger.LogTrace("[{LogKey}] metrics collected", Metrics.LogKey);</code></example>
    public const string LogKey = "MTR";

    /// <summary>Gets the meter name used for DevKit metrics.</summary>
    public const string MeterName = "bdk";

    /// <summary>Normalizes an instrument name to a lower-case, underscore-separated name with one DevKit prefix.</summary>
    /// <param name="name">The instrument name, with or without the <c>bdk_</c> prefix.</param>
    /// <returns>The canonical instrument name.</returns>
    /// <example><code>var name = Metrics.NormalizeName("StoragePermalinks.Operations"); // bdk_storagepermalinks_operations</code></example>
    public static string NormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var normalized = IsNormalizedName(name) ? name : NormalizePart(name);
        return normalized.StartsWith("bdk_", StringComparison.Ordinal) ? normalized : $"bdk_{normalized}";
    }

    /// <summary>
    /// Normalizes a free-form value into a metric-safe token.
    /// </summary>
    /// <param name="value">The value to normalize.</param>
    /// <returns>A normalized lower-case token using underscores as separators.</returns>
    public static string NormalizePart(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var builder = new StringBuilder(value.Length);
        var previousUnderscore = false;

        foreach (var character in value.Trim())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
                previousUnderscore = false;
                continue;
            }

            if (!previousUnderscore)
            {
                builder.Append('_');
                previousUnderscore = true;
            }
        }

        while (builder.Length > 0 && builder[^1] == '_')
        {
            builder.Length--;
        }

        return builder.Length == 0 ? "unknown" : builder.ToString();
    }

    /// <summary>
    /// Normalizes a CLR type name into a stable metric-safe token.
    /// </summary>
    /// <param name="type">The CLR type to normalize.</param>
    /// <returns>A normalized token derived from the supplied type.</returns>
    public static string NormalizeTypeName(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        return NormalizePart(FormatTypeName(type));
    }

    /// <summary>
    /// Builds a <c>bdk_</c>-prefixed instrument name from a family and optional underscore-separated parts.
    /// </summary>
    /// <param name="family">The base metric family.</param>
    /// <param name="parts">Optional parts appended to the family.</param>
    /// <returns>A lower-case instrument name containing only normalized parts and underscores.</returns>
    /// <example><code>var series = Metrics.Series("bdk_requester_send", "CreateOrder"); // bdk_requester_send_createorder</code></example>
    public static string Series(string family, params string[] parts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(family);

        var normalizedParts = parts
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Select(NormalizePart)
            .ToArray();

        return NormalizeName(normalizedParts.Length == 0
            ? family
            : $"{NormalizePart(family)}_{string.Join("_", normalizedParts)}");
    }

    /// <summary>
    /// Builds the failure series name for a base metric series.
    /// </summary>
    /// <param name="series">The base metric series.</param>
    /// <returns>The failure series name.</returns>
    /// <example><code>var name = Metrics.FailureSeries("jobs_execute"); // bdk_jobs_execute_failure</code></example>
    public static string FailureSeries(string series)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(series);

        return $"{NormalizeName(series)}_failure";
    }

    /// <summary>
    /// Builds the duration series name for a base metric series.
    /// </summary>
    /// <param name="series">The base metric series.</param>
    /// <returns>The duration histogram series name.</returns>
    /// <example><code>var name = Metrics.DurationSeries("jobs_execute"); // bdk_jobs_execute_duration</code></example>
    public static string DurationSeries(string series)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(series);

        return $"{NormalizeName(series)}_duration";
    }

    /// <summary>
    /// Builds the current live-view series name for a base metric series.
    /// </summary>
    /// <param name="series">The base metric series.</param>
    /// <returns>The current live-view series name.</returns>
    /// <example><code>var name = Metrics.CurrentSeries("jobs_execute"); // bdk_jobs_execute_current</code></example>
    public static string CurrentSeries(string series)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(series);

        return $"{NormalizeName(series)}_current";
    }

    private static bool IsNormalizedName(string name)
    {
        if (name[0] == '_' || name[^1] == '_') return false;

        var previousUnderscore = false;
        foreach (var character in name)
        {
            if (character == '_')
            {
                if (previousUnderscore) return false;
                previousUnderscore = true;
                continue;
            }

            if (character is not (>= 'a' and <= 'z' or >= '0' and <= '9')) return false;
            previousUnderscore = false;
        }

        return true;
    }

    private static string FormatTypeName(Type type)
    {
        var nullableType = Nullable.GetUnderlyingType(type);
        if (nullableType is not null)
        {
            return $"{FormatTypeName(nullableType)}_nullable";
        }

        if (type.IsArray)
        {
            return $"{FormatTypeName(type.GetElementType()!)}_array";
        }

        if (!type.IsGenericType)
        {
            var name = type.Name;
            var tickIndex = name.IndexOf('`');
            return tickIndex > -1 ? name[..tickIndex] : name;
        }

        var genericName = type.Name;
        var genericTickIndex = genericName.IndexOf('`');
        if (genericTickIndex > -1)
        {
            genericName = genericName[..genericTickIndex];
        }

        var genericArguments = type.GetGenericArguments().Select(FormatTypeName);

        return $"{genericName}_{string.Join("_", genericArguments)}";
    }
}
