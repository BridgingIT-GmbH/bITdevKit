// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web.Messaging.Dashboard;

using System.Globalization;
using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Messaging.Dashboard.Pages;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Provides the Messaging dashboard page descriptor and index card.
/// </summary>
/// <example>
/// <code>
/// var pages = provider.GetPages(httpContext);
/// </code>
/// </example>
public sealed class DashboardPageProvider(DashboardEndpointsOptions options) : IDashboardPageProvider
{
    /// <inheritdoc />
    public IEnumerable<DashboardPage> GetPages(HttpContext httpContext)
    {
        yield return new DashboardPage("messaging", "Messaging", "envelope-paper", DashboardEndpoints.BuildMessagingPath(options))
        {
            Group = "bdk",
            GroupOrder = 0,
            Order = 45,
            Description = "Message subscriptions, handlers and retained messages when available",
            Tooltip = "Broker messages and subscriptions",
            RememberedViews = new Dictionary<string, string>
            {
                ["operations"] = DashboardEndpoints.BuildMessagingPath(options),
                ["messages"] = DashboardEndpoints.BuildMessagingPath(options) + "/messages",
                ["diagnostics"] = DashboardEndpoints.BuildMessagingPath(options) + "/diagnostics"
            },
            Card = GetCardAsync
        };
    }

    private static async ValueTask<DashboardPageCard> GetCardAsync(HttpContext context)
    {
        var service = context.RequestServices.GetService<IMessageBrokerService>();
        var url = DashboardEndpoints.BuildMessagingPath(context.RequestServices.GetRequiredService<DashboardEndpointsOptions>());
        if (service is null)
        {
            if (!DashboardMessagingViewModel.HasMessaging(context.RequestServices))
            {
                return CreateCard("Unavailable", "AddMessaging() is not registered", url);
            }

            var subscriptions = context.RequestServices.GetServices<MessageSubscriptionRegistration>().Distinct().ToArray();
            var types = subscriptions.Select(s => s.MessageType).Distinct().Count();
            return CreateCard(subscriptions.Length.ToString("N0", CultureInfo.InvariantCulture),
                $"{types} message {(types == 1 ? "type" : "types")}", url, "Subscriptions");
        }

        if (context.RequestServices.GetService<IDatabaseReadyService>()?.IsReady() == false)
        {
            return CreateCard("-", "Database starting", url);
        }

        try
        {
            var stats = await service.GetMessageStatsAsync(isArchived: false, cancellationToken: context.RequestAborted);
            var detail = $"{stats.Pending.ToString("N0", CultureInfo.InvariantCulture)} pending, {stats.Processing.ToString("N0", CultureInfo.InvariantCulture)} processing, {stats.Failed.ToString("N0", CultureInfo.InvariantCulture)} failed";

            return CreateCard(stats.Total.ToString("N0", CultureInfo.InvariantCulture), detail, url);
        }
        catch (Exception ex)
        {
            return CreateCard("Error", ex.Message, url);
        }
    }

    private static DashboardPageCard CreateCard(string value, string detail, string url, string subtitle = "Broker messages") =>
        new("Messaging", subtitle, value)
        {
            Detail = detail,
            Icon = "envelope-paper",
            Url = url,
            Group = "bdk",
            GroupOrder = 0,
            Order = 45
        };
}
