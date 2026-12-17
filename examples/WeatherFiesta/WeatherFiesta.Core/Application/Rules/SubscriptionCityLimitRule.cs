// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

using BridgingIT.DevKit.Common;

/// <summary>
/// Rule that checks whether the user can add another city based on their subscription plan limits.
/// </summary>
public class SubscriptionCityLimitRule(WeatherLimits limits, long activeCityCount) : RuleBase
{
    /// <summary>
    /// Gets the message associated with the rule.
    /// </summary>
    public override string Message =>
        $"Subscription plan '{limits.PlanName}' allows up to {limits.MaxCities} cities.";

    /// <summary>
    /// Executes the validation rule.
    /// </summary>
    /// <returns>A <see cref="Result"/> indicating success or failure.</returns>
    public override Result Execute()
    {
        var max = limits.MaxCities;
        return Result.SuccessIf(max < 0 || activeCityCount < max, new DomainPolicyError([this.Message]));
    }
}
