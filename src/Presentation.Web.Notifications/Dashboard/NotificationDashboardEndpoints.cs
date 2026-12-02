namespace BridgingIT.DevKit.Presentation.Web.Notifications.Dashboard;

using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using HttpResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Maps the Notifications dashboard, delivery status, and test notification action.</summary>
/// <example><code>services.AddDashboard(options => options.Enabled());</code></example>
public sealed class NotificationDashboardEndpoints(DashboardEndpointsOptions dashboard) : EndpointsBase, IDashboardEndpoints
{
    private const int AliveFormSizeLimit = 65536;

    /// <inheritdoc />
    public override void Map(IEndpointRouteBuilder app)
    {
        if (!dashboard.Enabled || app.ServiceProvider.GetService<NotificationFeatureOptions>()?.Enabled != true ||
            app.ServiceProvider.GetService<IAuthenticationSchemeProvider>()
                ?.GetAllSchemesAsync().GetAwaiter().GetResult().Any() != true) return;
        var group = dashboard.AuthorizationMode == DashboardAuthorizationMode.Anonymous
            ? app.MapGroup(dashboard.GroupPath).WithTags(dashboard.GroupTag).ExcludeFromDescription().RequireAuthorization()
            : this.MapGroup(app, dashboard);
        group.RequireAuthorization(policy => policy.RequireAuthenticatedUser());
        group.MapDashboardPage<Pages.Index>("/notifications", "_bdk.Dashboard.Notifications", "Notifications")
            .AddEndpointFilter(async (invocation, next) =>
            {
                var context = invocation.HttpContext;
                var channels = NotificationAliveChannel.GetAvailable(context.RequestServices);
                if (channels.Count > 0)
                {
                    var tokens = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
                    var action = $"{context.Request.PathBase}{GetPath(dashboard)}/alive";
                    context.Items[typeof(NotificationAliveDialogModel)] = new NotificationAliveDialogModel(action, channels, tokens);
                }

                return await next(invocation);
            });
        group.MapDashboardPage<Pages.Content>("/notifications/data", "_bdk.Dashboard.Notifications.Content", "Notifications content");
        group.MapPost("/notifications/alive", this.QueueAliveAsync)
            .WithMetadata(new RequestSizeLimitAttribute(AliveFormSizeLimit))
            .WithName("_bdk.Dashboard.Notifications.Alive").ExcludeFromDescription();
        group.MapGet("/notifications/{id:guid}", (Guid id, HttpContext context) => ReadDeliveryAsync(id, context, asHtml: false))
            .WithName("_bdk.Dashboard.Notifications.Detail").ExcludeFromDescription();
        group.MapGet("/notifications/{id:guid}/details", (Guid id, HttpContext context) => ReadDeliveryAsync(id, context, asHtml: true))
            .WithName("_bdk.Dashboard.Notifications.DeliveryDetails").ExcludeFromDescription();
        this.IsRegistered = true;
    }

    /// <summary>Builds the notifications page path beneath the dashboard.</summary>
    /// <example><code>var path = NotificationDashboardEndpoints.GetPath(options);</code></example>
    public static string GetPath(DashboardEndpointsOptions options) => DashboardPath.Combine(options.GroupPath, "/notifications");

    private static async Task<HttpResult> ReadDeliveryAsync(Guid id, HttpContext context, bool asHtml)
    {
        var service = context.RequestServices.GetService<NotificationOutboxQueries>();
        if (service is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        var result = await service.FindAsync(id, context.RequestAborted);
        if (result.IsFailure) return ResultMapHttpExtensions.MapDefaultFailure((Result)result);

        return asHtml ? Results.RazorSlice<Pages.DeliveryDetails, NotificationHistoryItem>(result.Value) : Results.Ok(result.Value);
    }

    private async Task<HttpResult> QueueAliveAsync(HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (request.ContentLength > AliveFormSizeLimit)
            return Results.Problem("The test notification form is too large.", statusCode: StatusCodes.Status413PayloadTooLarge);
        if (request.ContentType?.Split(';', 2)[0].Trim().Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) != true)
            return Results.Problem("Submit the test notification form.", statusCode: StatusCodes.Status415UnsupportedMediaType);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = Math.Min(bodySize.MaxRequestBodySize ?? AliveFormSizeLimit, AliveFormSizeLimit);

        IFormCollection form;
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            form = await request.ReadFormAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is AntiforgeryValidationException or InvalidDataException)
        {
            return Results.BadRequest(new { detail = "The form could not be validated. Reload the page and try again." });
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.Problem("The test notification form is too large.", statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var channels = NotificationAliveChannel.GetAvailable(context.RequestServices);
        if (!channels.TryGetValue(form["type"].ToString(), out var channel))
            return Results.NotFound(new { detail = "This test notification channel is unavailable." });
        if (!Guid.TryParse(form["submissionId"], out var id) || id == Guid.Empty)
            return Results.BadRequest(new { detail = "The test notification needs a valid submission ID. Reload the page and try again." });

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in channel.Fields)
        {
            var input = form[$"field.{field.Name}"];
            var value = input.ToString();
            if (input.Count > 1 || value.Length > field.MaxLength || (field.Required && string.IsNullOrWhiteSpace(value)))
                return Results.BadRequest(new { detail = $"{field.Label} requires a valid value of up to {field.MaxLength} characters." });

            values.Add(field.Name, value);
        }

        var result = await channel.QueueAsync(context.RequestServices, id, values, cancellationToken);
        if (result.IsFailure) return ResultMapHttpExtensions.MapDefaultFailure(result);

        var statusUrl = $"{request.PathBase}{GetPath(dashboard)}/{result.Value.MessageId:D}";
        return Results.Accepted(statusUrl, new { result.Value.MessageId, statusUrl, nextSubmissionId = Guid.NewGuid() });
    }
}

/// <summary>Supplies available test forms and the antiforgery token to the dashboard dialog.</summary>
/// <example><code>var model = new NotificationAliveDialogModel(action, channels, tokens);</code></example>
/// <param name="Action">The test notification endpoint.</param>
/// <param name="Channels">The allowed test notification types and their inputs.</param>
/// <param name="Tokens">The generated antiforgery tokens for this request.</param>
public sealed record NotificationAliveDialogModel(string Action, IReadOnlyDictionary<string, NotificationAliveChannel> Channels,
    AntiforgeryTokenSet Tokens);

/// <summary>Shows the Notifications entry to authenticated dashboard operators.</summary>
/// <example><code>var pages = provider.GetPages(context);</code></example>
public sealed class NotificationDashboardPageProvider(DashboardEndpointsOptions dashboard) : IDashboardPageProvider
{
    /// <inheritdoc />
    public IEnumerable<DashboardPage> GetPages(HttpContext context)
    {
        if (context.RequestServices.GetService<NotificationFeatureOptions>()?.Enabled != true ||
            !context.User.Identities.Any(identity => identity.IsAuthenticated)) yield break;

        yield return new DashboardPage("notifications", "Notifications", "bell", NotificationDashboardEndpoints.GetPath(dashboard))
        {
            Group = "bdk", Order = 47, Description = "Notification delivery status and outbox history"
        };
    }
}
