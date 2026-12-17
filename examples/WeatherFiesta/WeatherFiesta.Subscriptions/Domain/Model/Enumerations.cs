// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Subscriptions.Model;

/// <summary>
/// Enumeration representing subscription plans with feature details.
/// </summary>
/// <example><code>var maxCities = SubscriptionPlan.Free.Details.MaxCities;</code></example>
[DebuggerDisplay("Id={Id}, Value={Value}")]
public partial class SubscriptionPlan : Enumeration
{
    /// <summary>Free plan with basic features.</summary>
    public static readonly SubscriptionPlan Free = new(0, nameof(Free), "Basic free plan",
        new SubscriptionPlanDetails(3, 7, false, false));

    /// <summary>Basic plan for individuals.</summary>
    public static readonly SubscriptionPlan Basic = new(1, nameof(Basic), "Standard plan for individuals",
        new SubscriptionPlanDetails(10, 16, true, true));

    /// <summary>Professional plan.</summary>
    public static readonly SubscriptionPlan Pro = new(2, nameof(Pro), "Professional plan",
        new SubscriptionPlanDetails(25, 16, true, true));

    /// <summary>Enterprise plan with unlimited features.</summary>
    public static readonly SubscriptionPlan Enterprise = new(3, nameof(Enterprise), "Enterprise plan",
        new SubscriptionPlanDetails(-1, 16, true, true));

    /// <summary>Gets the human-readable description of this plan.</summary>
    public string Description { get; private set; }

    /// <summary>Gets the feature details for this plan.</summary>
    public SubscriptionPlanDetails Details { get; private set; }
}

/// <summary>
/// Represents the feature details for a subscription plan.
/// </summary>
/// <param name="maxCities">Maximum number of cities allowed (-1 for unlimited).</param>
/// <param name="maxForecastDays">Maximum number of forecast days allowed.</param>
/// <param name="allowsComparison">Whether city comparison is allowed.</param>
/// <param name="allowsExport">Whether data export is allowed.</param>
/// <example><code>var limits = new SubscriptionPlanDetails(3, 7, false, false);</code></example>
public class SubscriptionPlanDetails(int maxCities, int maxForecastDays, bool allowsComparison, bool allowsExport)
{
    /// <summary>Gets the maximum number of cities allowed (-1 for unlimited).</summary>
    public int MaxCities { get; } = maxCities;

    /// <summary>Gets the maximum number of forecast days allowed.</summary>
    public int MaxForecastDays { get; } = maxForecastDays;

    /// <summary>Gets a value indicating whether city comparison is allowed.</summary>
    public bool AllowsComparison { get; } = allowsComparison;

    /// <summary>Gets a value indicating whether data export is allowed.</summary>
    public bool AllowsExport { get; } = allowsExport;
}

/// <summary>
/// Enumeration representing subscription status values.
/// </summary>
/// <example><code>var status = SubscriptionStatus.Active;</code></example>
[DebuggerDisplay("Id={Id}, Value={Value}")]
public partial class SubscriptionStatus : Enumeration
{
    /// <summary>Subscription is awaiting activation.</summary>
    public static readonly SubscriptionStatus Pending = new(0, nameof(Pending), true, "Subscription is awaiting activation");

    /// <summary>Subscription is active.</summary>
    public static readonly SubscriptionStatus Active = new(1, nameof(Active), true, "Subscription is active");

    /// <summary>Subscription has been cancelled.</summary>
    public static readonly SubscriptionStatus Cancelled = new(2, nameof(Cancelled), true, "Subscription has been cancelled");

    /// <summary>Subscription has expired.</summary>
    public static readonly SubscriptionStatus Expired = new(3, nameof(Expired), true, "Subscription has expired");

    /// <summary>Gets a value indicating whether this status is enabled.</summary>
    public bool Enabled { get; private set; }

    /// <summary>Gets the human-readable description of this status.</summary>
    public string Description { get; private set; }
}

/// <summary>
/// Enumeration representing subscription billing cycle options.
/// </summary>
/// <example><code>var cycle = SubscriptionBillingCycle.Monthly;</code></example>
[DebuggerDisplay("Id={Id}, Value={Value}")]
public partial class SubscriptionBillingCycle : Enumeration
{
    /// <summary>No recurring billing.</summary>
    public static readonly SubscriptionBillingCycle Never = new(0, nameof(Never), false, "No recurring billing");

    /// <summary>Monthly billing cycle.</summary>
    public static readonly SubscriptionBillingCycle Monthly = new(1, nameof(Monthly), true, "Monthly billing cycle", true);

    /// <summary>Annual billing cycle.</summary>
    public static readonly SubscriptionBillingCycle Yearly = new(2, nameof(Yearly), true, "Annual billing cycle", true);

    /// <summary>Gets a value indicating whether this billing cycle is enabled.</summary>
    public bool Enabled { get; private set; }

    /// <summary>Gets the human-readable description of this billing cycle.</summary>
    public string Description { get; private set; }

    /// <summary>Gets a value indicating whether auto-renewal is enabled.</summary>
    public bool AutoRenew { get; private set; }
}
