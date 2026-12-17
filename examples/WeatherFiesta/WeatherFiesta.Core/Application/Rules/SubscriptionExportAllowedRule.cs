// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

using BridgingIT.DevKit.Common;

/// <summary>
/// Rule that checks whether the user's subscription plan allows data export.
/// </summary>
public class SubscriptionExportAllowedRule(WeatherLimits limits) : RuleBase
{
    /// <summary>
    /// Gets the message associated with the rule.
    /// </summary>
    public override string Message =>
        $"Subscription plan '{limits.PlanName}' does not allow data export.";

    /// <summary>
    /// Executes the validation rule.
    /// </summary>
    /// <returns>A <see cref="Result"/> indicating success or failure.</returns>
    public override Result Execute() =>
        Result.SuccessIf(limits.AllowsExport, new DomainPolicyError([this.Message]));
}
