// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;

using BridgingIT.DevKit.Domain.Repositories;

/// <summary>Provides the active subscription for a user, reactivating their existing row when needed.</summary>
/// <example><code>var subscription = await service.GetOrCreateActiveAsync(userId, cancellationToken);</code></example>
public sealed class UserSubscriptionService(IGenericRepository<UserSubscription> subscriptions)
{
    /// <summary>Loads the user's subscription, creates the free plan when absent, or restores a soft-deleted plan.</summary>
    /// <example><code>var result = await service.GetOrCreateActiveAsync(userId, cancellationToken);</code></example>
    public async Task<Result<UserSubscription>> GetOrCreateActiveAsync(string userId, CancellationToken cancellationToken = default)
    {
        // The repository includes deleted rows so reactivation can reuse the user's only subscription.
        var existing = await subscriptions.FindOneResultAsync(new SubscriptionByUserSpecification(userId), cancellationToken: cancellationToken);
        if (existing.HasError<NotFoundError>())
        {
            return await UserSubscription.CreateFree(userId).InsertAsync(cancellationToken);
        }

        if (existing.IsFailure)
        {
            return existing;
        }

        if (existing.Value.AuditState.IsDeleted())
        {
            existing.Value.Reactivate();
            existing = await subscriptions.UpdateResultAsync(existing.Value, cancellationToken);
        }

        return existing.IsFailure || existing.Value.IsActive
            ? existing
            : Result<UserSubscription>.Failure(new DomainPolicyError(["Subscription is not active."]));
    }
}
