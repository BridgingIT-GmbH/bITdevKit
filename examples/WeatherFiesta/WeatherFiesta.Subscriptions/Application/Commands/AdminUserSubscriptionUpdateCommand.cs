// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;

using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;

/// <summary>
/// Admin command to update a user's subscription plan, status, and billing cycle.
/// </summary>
/// <example><code>var command = new AdminUserSubscriptionUpdateCommand { UserId = userId, Model = update };</code></example>
[Command]
[HandlerDatabaseTransaction(contextName: "Subscriptions")]
[HandlerTimeout(5000)]
public partial class AdminUserSubscriptionUpdateCommand
{
    /// <summary>Creates a request for the administration endpoint.</summary>
    /// <example><code>var request = new AdminUserSubscriptionUpdateCommand { UserId = id, Model = update };</code></example>
    public AdminUserSubscriptionUpdateCommand()
    {
    }

    /// <summary>Gets or sets the user identifier whose subscription to update.</summary>
    [ValidateNotEmpty("User ID is required.")]
    [ValidateValidGuid("Invalid user ID format.")]
    public string UserId { get; set; }

    /// <summary>Gets or sets the requested plan, status and billing interval.</summary>
    /// <example><code>request.Model = update;</code></example>
    [ValidateNotNull]
    public AdminSubscriptionUpdateModel Model { get; set; }

    [Validate]
    private static void Validate(InlineValidator<AdminUserSubscriptionUpdateCommand> validator)
    {
        validator.RuleFor(c => c.Model.Plan).NotNull().NotEmpty();
        validator.RuleFor(c => c.Model.Status).NotNull().NotEmpty();
        validator.RuleFor(c => c.Model.BillingCycle).NotNull().NotEmpty();
    }

    [Handle]
    private async Task<Result<UserSubscriptionModel>> HandleAsync(
        IMapper mapper,
        ActiveEntityContext<UserSubscription, UserSubscriptionId> subscriptions,
        INotifier notifier,
        CancellationToken cancellationToken)
    {
        var spec = new SubscriptionByUserSpecification(this.UserId);
        var subscriptionResult = await UserSubscription.FindOneAsync(subscriptions, spec, null, cancellationToken);
        if (subscriptionResult.IsFailure || subscriptionResult.Value == null)
        {
            return Result<UserSubscriptionModel>.Failure("Subscription not found for user.");
        }

        var subscription = subscriptionResult.Value;
        if (this.Model.EndDate < subscription.StartDate)
        {
            return Result<UserSubscriptionModel>.Failure(new ValidationError("The end date cannot precede the subscription start date."));
        }

        var plan = SubscriptionPlan.GetAll().FirstOrDefault(p => p.Value == this.Model.Plan);
        if (plan is null)
        {
            return Result<UserSubscriptionModel>.Failure($"Invalid plan: {this.Model.Plan}. Valid values: Free, Basic, Pro, Enterprise.");
        }

        var billingCycle = SubscriptionBillingCycle.GetAll().FirstOrDefault(b => b.Value == this.Model.BillingCycle);
        if (billingCycle is null)
        {
            return Result<UserSubscriptionModel>.Failure($"Invalid billing cycle: {this.Model.BillingCycle}. Valid values: Never, Monthly, Yearly.");
        }

        var status = SubscriptionStatus.GetAll().FirstOrDefault(s => s.Value == this.Model.Status);
        if (status is null)
        {
            return Result<UserSubscriptionModel>.Failure($"Invalid status: {this.Model.Status}. Valid values: Pending, Active, Cancelled, Expired.");
        }

        var previous = (subscription.Plan, subscription.Status, subscription.EndDate);
        subscription.ChangePlan(plan, billingCycle);

        // Update status
        switch (status.Value)
        {
            case "Active":
                subscription.Activate();
                break;
            case "Cancelled":
                subscription.Cancel();
                break;
            case "Expired":
                subscription.Expire();
                break;
            case "Pending":
                subscription.MarkPending();
                break;
        }

        if (this.Model.EndDate.HasValue)
        {
            subscription.SetEndDate(this.Model.EndDate.Value);
        }

        var result = await subscription.UpdateAsync(subscriptions, cancellationToken);
        if (result.IsFailure)
        {
            return result.Wrap<UserSubscriptionModel>();
        }

        if (previous != (subscription.Plan, subscription.Status, subscription.EndDate))
        {
            var change = new SubscriptionChangedNotification(subscription.UserId, subscription.IsActive, subscription.Plan.Details.MaxCities);
            var scheduled = await notifier.PublishAfterCommitAsync(change, cancellationToken: cancellationToken);
            if (scheduled.IsFailure)
            {
                return Result<UserSubscriptionModel>.Failure(scheduled.Messages, scheduled.Errors);
            }
        }

        return result.Wrap(mapper.Map<UserSubscription, UserSubscriptionModel>(subscription));
    }
}

/// <summary>
/// Model for admin subscription update requests.
/// </summary>
/// <example><code>var update = new AdminSubscriptionUpdateModel { Plan = "Basic", Status = "Active", BillingCycle = "Monthly" };</code></example>
public class AdminSubscriptionUpdateModel
{
    /// <summary>Gets or sets the plan name (Free, Basic, Pro, Enterprise).</summary>
    public string Plan { get; set; }

    /// <summary>Gets or sets the status (Pending, Active, Cancelled, Expired).</summary>
    public string Status { get; set; }

    /// <summary>Gets or sets the billing cycle (Never, Monthly, Yearly).</summary>
    public string BillingCycle { get; set; }

    /// <summary>Gets or sets the optional end date.</summary>
    public DateTime? EndDate { get; set; }
}
