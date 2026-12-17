// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;

using BridgingIT.DevKit.Common;

/// <summary>Contains only the current plan's public weather limits. A negative city limit means unlimited.</summary>
/// <example><code>var days = info.MaxForecastDays;</code></example>
public sealed record SubscriptionInfo(
    string PlanName, int MaxCities, int MaxForecastDays, bool AllowsComparison, bool AllowsExport);
