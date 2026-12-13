// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web;

using System.Net;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using IResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>
/// Maps the system metrics discovery and snapshot endpoints.
/// </summary>
/// <example>
/// <code>
/// services.AddMetrics(options => options
///     .Enabled(true)
///     .AddEndpoints(true));
/// </code>
/// </example>
public class MetricsEndpoints(
    MetricsEndpointsOptions options = null) : EndpointsBase
{
    private readonly MetricsEndpointsOptions options = options ?? new MetricsEndpointsOptions();

    /// <inheritdoc />
    public override void Map(IEndpointRouteBuilder app)
    {
        if (!this.options.Enabled)
        {
            return;
        }

        var group = this.MapGroup(app, this.options);

        group.MapGet(string.Empty, this.GetMetrics)
            .WithName("_bdk.Metrics.Get")
            .Produces<Dictionary<string, string>>()
            .Produces<ProblemDetails>((int)HttpStatusCode.InternalServerError);

        if (this.options.BdkEnabled)
        {
            group.MapGet("bdk", (Delegate)((HttpContext context) => this.ReadDurableAsync(context, "app")))
                .WithName("_bdk.Metrics.GetBdk")
                .Produces<MetricsApiResponse<MetricsSnapshotModel>>()
                .Produces<ProblemDetails>((int)HttpStatusCode.InternalServerError)
                .Produces<ProblemDetails>((int)HttpStatusCode.ServiceUnavailable);
        }

        if (this.options.DotNetEnabled)
        {
            group.MapGet("dotnet", (Delegate)((HttpContext context) => this.ReadDurableAsync(context, "dotnet")))
                .WithName("_bdk.Metrics.GetDotNet")
                .Produces<MetricsApiResponse<IReadOnlyList<MetricsRunRuntime>>>()
                .Produces<ProblemDetails>((int)HttpStatusCode.InternalServerError)
                .Produces<ProblemDetails>((int)HttpStatusCode.ServiceUnavailable);
        }

        if (this.options.AspNetEnabled)
        {
            group.MapGet("aspnet", (Delegate)((HttpContext context) => this.ReadDurableAsync(context, "aspnet")))
                .WithName("_bdk.Metrics.GetAspNet")
                .Produces<MetricsApiResponse<MetricsHttpSnapshot>>()
                .Produces<ProblemDetails>((int)HttpStatusCode.InternalServerError)
                .Produces<ProblemDetails>((int)HttpStatusCode.ServiceUnavailable);

            group.MapGet("aspnet/routes", (Delegate)((HttpContext context) => this.ReadDurableAsync(context, "routes")))
                .WithName("_bdk.Metrics.GetAspNetRoutes")
                .Produces<MetricsApiResponse<AspNetRouteMetricsSnapshotModel>>()
                .Produces<ProblemDetails>((int)HttpStatusCode.InternalServerError)
                .Produces<ProblemDetails>((int)HttpStatusCode.ServiceUnavailable);
        }

        if (this.options.OverviewEnabled)
        {
            group.MapGet("overview", (Delegate)((HttpContext context) => this.ReadDurableAsync(context, "overview")))
                .WithName("_bdk.Metrics.GetOverview")
                .Produces<MetricsApiResponse<MetricsOverviewSnapshotModel>>()
                .Produces<ProblemDetails>((int)HttpStatusCode.InternalServerError)
                .Produces<ProblemDetails>((int)HttpStatusCode.ServiceUnavailable);
        }
    }

    /// <summary>
    /// Returns the metrics endpoint discovery document.
    /// </summary>
    /// <param name="httpContext">The current HTTP context.</param>
    /// <returns>The discovery response.</returns>
    public IResult GetMetrics(HttpContext httpContext)
    {
        var host = $"{httpContext.Request.Scheme}://{httpContext.Request.Host.Value.Trim('/')}";
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        if (this.options.BdkEnabled)
        {
            result["bdk"] = $"{host}/{this.options.GroupPath.Trim('/')}/bdk";
        }

        if (this.options.OverviewEnabled)
        {
            result["overview"] = $"{host}/{this.options.GroupPath.Trim('/')}/overview";
        }

        if (this.options.DotNetEnabled)
        {
            result["dotnet"] = $"{host}/{this.options.GroupPath.Trim('/')}/dotnet";
        }

        if (this.options.AspNetEnabled)
        {
            result["aspnet"] = $"{host}/{this.options.GroupPath.Trim('/')}/aspnet";
            result["aspnetRoutes"] = $"{host}/{this.options.GroupPath.Trim('/')}/aspnet/routes";
        }

        return Results.Ok(result);
    }

    private async Task<IResult> ReadDurableAsync(HttpContext context, string view)
    {
        try
        {
            var selection = MetricsDashboardSelection.Resolve(context, context.RequestServices.GetRequiredService<INodeIdentityProvider>());
            var result = await context.RequestServices.GetRequiredService<MetricsDashboardQueryService>().ReadAsync(selection, context.RequestAborted);
            if (!result.IsSuccess) return Results.Problem("Durable metrics unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
            var value = result.Value;
            context.Response.Headers.CacheControl = "no-store";
            object snapshot = view switch
            {
                "dotnet" => value.Runtimes,
                "aspnet" => new MetricsHttpSnapshot(value.Http, value.Requests),
                "routes" => value.Routes,
                "overview" => MetricsDashboardQueryService.BuildOverview(value.App),
                _ => value.App
            };

            return Results.Json(new MetricsApiResponse<object>(selection, snapshot, MetricsApiCoverage.From(value.Coverage)));
        }
        catch (ArgumentException) { return Results.BadRequest("Invalid node/run selection."); }
    }
}
