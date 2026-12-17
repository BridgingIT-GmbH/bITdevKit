// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Presentation.Web.Server.Dashboard;

using BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

/// <summary>Combines Core profiles and subscription administration in the host's administrator dashboard.</summary>
/// <example><code>services.AddDashboard(o => o.WithPluginAssemblyContaining&lt;UserSubscriptionsDashboard&gt;());</code></example>
public sealed class UserSubscriptionsDashboard(DashboardEndpointsOptions options) : DashboardPageSet(options)
{
    /// <inheritdoc/>
    protected override void Configure(DashboardPageSetBuilder pages)
    {
        pages.WithTags("_bdk.Dashboard.WeatherFiesta.Subscriptions");
        pages.Group("Subscriptions", 110)
            .Page("user-subscriptions", "/app/subscriptions/users")
                .Title("Users & Plans")
                .Icon("people")
                .Order(0)
                .Description("Manage WeatherFiesta profiles, subscription plans and API access")
                .Razor<Pages.Users>()
                .Content<Pages.UsersContent>()
                .Put("/{userId:guid}/profile", UpdateProfileAsync)
                    .Name("_bdk.Dashboard.WeatherFiesta.Subscriptions.Profile")
                .Put("/{userId:guid}/subscription", UpdateSubscriptionAsync)
                    .Name("_bdk.Dashboard.WeatherFiesta.Subscriptions.Update")
                .Delete("/{userId:guid}", DeleteProfileAsync)
                    .Name("_bdk.Dashboard.WeatherFiesta.Subscriptions.Delete");
    }

    /// <summary>Establishes the anti-forgery cookie before Razor starts writing and validates every dashboard mutation.</summary>
    /// <example><code>dashboard.Map(app);</code></example>
    public override void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(string.Empty).AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
            context.Response.Headers.CacheControl = "no-store";
            if (HttpMethods.IsGet(context.Request.Method))
            {
                context.Items[typeof(AntiforgeryTokenSet)] = antiforgery.GetAndStoreTokens(context);
            }
            else if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }

            return await next(invocation);
        });
        base.Map(group);
    }

    private static async Task<IResult> UpdateProfileAsync(
        [FromServices] IRequester requester, [FromRoute] string userId, [FromBody] UserProfileUpdateModel model, CancellationToken token)
        => (await requester.SendAsync(new UserProfileUpdateCommand(userId, model), cancellationToken: token)).MapHttpNoContent();

    private static async Task<IResult> UpdateSubscriptionAsync(
        [FromServices] IRequester requester, [FromRoute] string userId, [FromBody] AdminSubscriptionUpdateModel model, CancellationToken token)
        => (await requester.SendAsync(new AdminUserSubscriptionUpdateCommand { UserId = userId, Model = model },
            cancellationToken: token)).MapHttpNoContent();

    private static async Task<IResult> DeleteProfileAsync(
        [FromServices] IRequester requester, [FromRoute] string userId, CancellationToken token)
        => (await requester.SendAsync(new AdminUserDeleteCommand(userId), cancellationToken: token)).MapHttpNoContent();
}
