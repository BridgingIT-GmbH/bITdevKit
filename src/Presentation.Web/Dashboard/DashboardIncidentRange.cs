// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using System.Globalization;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;

/// <summary>A resolved UTC interval including its start and excluding its end. Only presets advance on refresh.</summary>
/// <example><code>var window = DashboardIncidentRange.Parse(context.Request.Query, clock);</code></example>
public sealed record DashboardIncidentRange
{
    private DashboardIncidentRange(long from, long to, string preset)
    {
        if (from >= to || to - from > 604800000) throw new ArgumentException("Select a positive interval up to seven days.");
        this.From = from;
        this.To = to;
        this.Preset = preset;
    }

    /// <summary>Gets the inclusive first UTC millisecond.</summary>
    /// <example><code>var start = window.From;</code></example>
    public long From { get; }

    /// <summary>Gets the first excluded UTC millisecond.</summary>
    /// <example><code>var inclusiveEnd = window.To - 1;</code></example>
    public long To { get; }

    /// <summary>Gets the rolling preset, or null for a pinned interval.</summary>
    /// <example><code>var fixedRange = window.Preset is null;</code></example>
    public string Preset { get; }

    /// <summary>Resolves one history window per dashboard request, including all partial views.</summary>
    /// <example><code>var window = DashboardIncidentRange.Window(context, "6h");</code></example>
    public static MetricsHistoryWindow Window(HttpContext context, string defaultRange)
    {
        if (context.Items[typeof(MetricsHistoryWindow)] is MetricsHistoryWindow existing) return existing;
        var range = Parse(context.Request.Query, context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System, defaultRange);
        var window = new MetricsHistoryWindow(range.From, range.To);
        context.Items[typeof(MetricsHistoryWindow)] = window;
        return window;
    }

    /// <summary>Detects an explicit history request, including incomplete bounds that must be validated.</summary>
    /// <example><code>if (DashboardIncidentRange.Requested(query)) return ReadHistory();</code></example>
    public static bool Requested(IQueryCollection query) => query.ContainsKey("range") || query.ContainsKey("fromUtc") || query.ContainsKey("toUtc");

    /// <summary>Validates preset or exact timestamps without inheriting the operating system time zone.</summary>
    /// <example><code>var window = DashboardIncidentRange.Parse(query, clock, "6h");</code></example>
    public static DashboardIncidentRange Parse(IQueryCollection query, TimeProvider clock, string defaultRange = "15m")
    {
        if (query["range"].Count > 1 || query["fromUtc"].Count > 1 || query["toUtc"].Count > 1)
            throw new ArgumentException("Repeated time selection.");
        if (!query.ContainsKey("fromUtc") && !query.ContainsKey("toUtc"))
            return Resolve(query["range"].FirstOrDefault() ?? defaultRange, clock);
        if (query.ContainsKey("range")) throw new ArgumentException("Choose a preset or explicit dates.");
        return new(ParseInstant(query["fromUtc"]), ParseInstant(query["toUtc"]), null);
    }

    /// <summary>Resolves one rolling interval against a single clock reading.</summary>
    /// <example><code>var lastHour = DashboardIncidentRange.Resolve("1h", clock);</code></example>
    public static DashboardIncidentRange Resolve(string preset, TimeProvider clock)
    {
        var minutes = preset switch
        {
            "15m" => 15, "1h" => 60, "6h" => 360, "24h" => 1440, "7d" => 10080,
            _ => throw new ArgumentException("Unknown time range.", nameof(preset))
        };
        var end = clock.GetUtcNow().ToUnixTimeSeconds() * 1000;
        return new(end - minutes * 60000L, end, preset);
    }

    /// <summary>Pins a chart viewport to the intersection with the accepted response.</summary>
    /// <example><code>var visible = window.IntersectZoom(left, right);</code></example>
    public DashboardIncidentRange IntersectZoom(double left, double right)
    {
        if (!double.IsFinite(left) || !double.IsFinite(right) || left >= right || left >= this.To || right <= this.From)
            throw new ArgumentException("Select a range inside the chart.");
        return new((long)Math.Max(this.From, Math.Floor(left)), (long)Math.Min(this.To, Math.Ceiling(right)), null);
    }

    /// <summary>Formats the precise UTC timestamps used in links and data responses.</summary>
    /// <example><code>var timestamp = DashboardIncidentRange.Format(window.From);</code></example>
    public static string Format(long milliseconds) => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
        .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Writes a rolling selection for refresh or a fixed interval for investigation.</summary>
    /// <example><code>var permanentLink = window.WriteQuery(true);</code></example>
    public string WriteQuery(bool freeze = false) => !freeze && this.Preset != null ? "range=" + this.Preset :
        "fromUtc=" + Format(this.From) + "&toUtc=" + Format(this.To);

    private static long ParseInstant(string value)
    {
        if (value is not { Length: >= 16 and <= 33 } ||
            !DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant) ||
            instant.Ticks % TimeSpan.TicksPerMillisecond != 0 || DashboardDateTime.ParseUtc(value) is not { } parsed)
            throw new ArgumentException("Use an ISO date and time with millisecond precision.");
        return parsed.ToUnixTimeMilliseconds();
    }
}
