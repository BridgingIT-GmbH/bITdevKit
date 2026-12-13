// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using IResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Shares selected durable chart responses across feature diagnostics.</summary>
/// <example><code>group.MapGet("/charts", context => MetricsDurableEndpoints.ReadHistoryAsync(context, "system_metrics"));</code></example>
public static class MetricsDurableEndpoints
{
    /// <summary>Returns bounded persisted history without a live sampler fallback.</summary>
    /// <example><code>var response = await MetricsDurableEndpoints.ReadHistoryAsync(context, "diagnostics_jobs");</code></example>
    public static async Task<IResult> ReadHistoryAsync(HttpContext context, string source)
    {
        try
        {
            var identities = context.RequestServices.GetRequiredService<INodeIdentityProvider>();
            var dashboard = context.RequestServices.GetRequiredService<MetricsDashboardQueryService>();
            Result<object> result;
            if (DashboardIncidentRange.Requested(context.Request.Query))
            {
                var selection = DashboardIncidentSelection.Read(context, identities, context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System);
                result = await dashboard.ReadWindowAsync(selection, source, context.RequestAborted);
                if (result.IsSuccess)
                {
                    context.Response.Headers.CacheControl = "no-store";
                    var range = selection.Range;
                    var resolution = new MetricsHistoryWindow(range.From, range.To).ResolutionSeconds;
                    var bytes = DashboardIncidentPayload.Serialize(result.Value, () => new
                    {
                        enabled = true, observed = false, complete = false, samples = Array.Empty<object>(), ownerSeries = Array.Empty<object>(),
                        bucketSeconds = resolution, sourceStatus = "Partial history",
                        coverage = new MetricsHistoryCoverage("partial", ["budget"], false, null, 0, 0,
                            DateTimeOffset.FromUnixTimeMilliseconds(range.From), DateTimeOffset.FromUnixTimeMilliseconds(range.To), resolution)
                    });
                    return Results.Bytes(bytes, "application/json");
                }
            }
            else
            {
                result = await dashboard.ReadHistoryAsync(MetricsDashboardSelection.Resolve(context, identities), source, context.RequestAborted);
            }

            context.Response.Headers.CacheControl = "no-store";
            return result.IsSuccess ? Results.Json(result.Value) : Results.Problem("Durable metrics unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (ArgumentException) { return Results.BadRequest("Invalid interval or node/run selection."); }
    }
}
