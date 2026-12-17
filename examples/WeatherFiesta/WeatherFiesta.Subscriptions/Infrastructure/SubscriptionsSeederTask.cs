// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.Modules.Subscriptions;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Subscriptions.Model;

/// <summary>Initializes plan storage after the host database is ready and seeds missing demonstration users.</summary>
/// <example><code>await task.ExecuteAsync(token);</code></example>
public sealed class SubscriptionsSeederTask(SubscriptionsDbContext context, IDatabaseReadyService readiness) : IStartupTask
{
    /// <inheritdoc/>
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        await readiness.WaitForReadyAsync(timeout: TimeSpan.FromMinutes(2), cancellationToken: cancellationToken);
        await context.InitializeSchemaAsync(cancellationToken);
        var users = FakeUsers.Starwars;
        var ids = users.Select(user => user.Id).ToArray();
        var existing = await context.UserSubscriptions.IgnoreQueryFilters()
            .Where(s => ids.Contains(s.UserId))
            .Select(s => s.UserId)
            .ToListAsync(cancellationToken);
        foreach (var user in users)
        {
            if (existing.Contains(user.Id))
            {
                continue;
            }

            var plan = user.Email switch
            {
                "luke.skywalker@starwars.com" => SubscriptionPlan.Enterprise,
                "yoda@starwars.com" or "darth.vader@starwars.com" => SubscriptionPlan.Pro,
                "obi.wan@starwars.com" => SubscriptionPlan.Basic,
                _ => SubscriptionPlan.Free
            };
            var subscription = UserSubscription.CreateFree(user.Id);
            if (plan != SubscriptionPlan.Free)
            {
                subscription.ChangePlan(plan, plan == SubscriptionPlan.Enterprise
                    ? SubscriptionBillingCycle.Yearly
                    : SubscriptionBillingCycle.Monthly);
            }

            subscription.AuditState.SetCreated("seed", nameof(SubscriptionsSeederTask));
            context.UserSubscriptions.Add(subscription);
        }

        await context.SaveChangesAsync(cancellationToken);
    }
}
