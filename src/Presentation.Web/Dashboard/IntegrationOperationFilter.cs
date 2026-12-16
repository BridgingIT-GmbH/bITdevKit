// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using System.Security.Claims;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Identifies a fixed dashboard route without trusting action names supplied by a form.</summary>
/// <example><code>route.WithMetadata(new IntegrationRoute("certificates", "reload-all", Confirm: true, Host: true));</code></example>
public sealed record IntegrationRoute(string Feature, string Action = null, bool Confirm = false, bool Host = false)
{
    internal static bool IsProtected(HttpRequest request)
    {
        if (request.HttpContext.GetEndpoint()?.Metadata.GetMetadata<IntegrationRoute>() is not null)
        {
            return true;
        }

        // Profiling can run before routing. Match segment boundaries at the configured dashboard root.
        var options = request.HttpContext.RequestServices?.GetService<DashboardEndpointsOptions>();
        return options is { Enabled: true } &&
            (request.Path.StartsWithSegments(DashboardPath.Combine(options.GroupPath, "integrations")) ||
             request.Path.StartsWithSegments(DashboardPath.Combine(options.GroupPath, "secrets")));
    }
}

/// <summary>Guards dashboard forms before binding inputs or invoking operational services.</summary>
/// <example><code>group.AddEndpointFilter&lt;IntegrationOperationFilter&gt;();</code></example>
public sealed class IntegrationOperationFilter : IEndpointFilter
{
    private const int MaximumFormBytes = 16 * 1024 * 1024;

    /// <summary>Checks page and operation access, validates the antiforgery token and records the outcome.</summary>
    /// <example><code>await filter.InvokeAsync(context, next);</code></example>
    public async ValueTask<object> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        var route = http.GetEndpoint()?.Metadata.GetMetadata<IntegrationRoute>();
        if (route is null)
        {
            return Results.NotFound();
        }

        var outcome = "Denied";
        var target = route.Host ? "This host" : "Unverified";
        try
        {
            if (route.Feature == "secrets" && !await IntegrationDashboardRegistration.CanReadSecretsAsync(http))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var manager = await IntegrationDashboardRegistration.CanManageAsync(http, route.Feature);
            if (route.Action is null)
            {
                if (manager)
                {
                    http.Items[typeof(AntiforgeryTokenSet)] = http.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(http);
                }

                return await next(context);
            }

            if (!manager || !HttpMethods.IsPost(http.Request.Method))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!http.Request.HasFormContentType || http.Request.ContentLength > MaximumFormBytes)
            {
                return Results.BadRequest();
            }

            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            {
                size.MaxRequestBodySize = Math.Min(size.MaxRequestBodySize ?? MaximumFormBytes, MaximumFormBytes);
            }

            await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            if (!route.Host)
            {
                if (form["name"].Count != 1 || string.IsNullOrWhiteSpace(form["name"]) || form["name"].ToString().Any(char.IsControl))
                {
                    return Results.BadRequest();
                }

                target = form["name"].ToString();
            }

            if (route.Confirm && form["confirm"] != "true")
            {
                return Results.BadRequest();
            }

            var result = await next(context);
            outcome = result is IStatusCodeHttpResult { StatusCode: >= 400 and < 500 } ? "Rejected"
                : result is IStatusCodeHttpResult { StatusCode: >= 500 } ? "Failed" : "Succeeded";
            return result;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            outcome = "Cancelled";
            throw;
        }
        catch (Exception error) when (error is AntiforgeryValidationException or InvalidDataException or BadHttpRequestException)
        {
            return Results.BadRequest();
        }
        catch (Exception)
        {
            // An optional provider can throw an exception containing credentials. Never forward its message.
            outcome = "Failed";
            return Results.Text("Operation unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        finally
        {
            if (route.Action is not null)
            {
                Audit(http, route, target, outcome);
            }
        }
    }

    internal static void Audit(HttpContext http, IntegrationRoute route, string target, string outcome)
    {
        var logger = http.RequestServices.GetRequiredService<ILogger<IntegrationOperationFilter>>();
        var actor = http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? http.User.FindFirstValue("sub") ?? http.User.Identity?.Name ?? "Anonymous";
        var now = (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        logger.Log(outcome == "Succeeded" ? LogLevel.Information : LogLevel.Warning,
            "[Dashboard] {Feature} {Action} by {Actor} on {Target} at {TimeUtc} {Outcome} (correlationId={CorrelationId})",
            route.Feature, route.Action, actor, target, now, outcome, CorrelationId.Current ?? http.TraceIdentifier);
    }
}

/// <summary>Contains only a form destination, action label and opaque metadata needed for a conditional operation.</summary>
/// <example><code>var form = new IntegrationForm(url, "Reload", name);</code></example>
public sealed record IntegrationForm(string Url, string Label, string Name = null, string Confirmation = null, string Revision = null, string Version = null);
