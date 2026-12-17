// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;

/// <summary>Translates the current subscription into the limits used by Core's weather rules.</summary>
/// <example><code>var result = await access.GetCurrentAsync(token);</code></example>
public sealed class WeatherAccessService(ISubscriptionContract subscriptions)
{
    /// <summary>Reads the current limits for each operation and preserves provider failures.</summary>
    /// <example><code>var limits = await access.GetCurrentAsync(token);</code></example>
    public async Task<Result<WeatherLimits>> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        var current = await subscriptions.GetCurrentAsync(cancellationToken);
        if (current.IsFailure)
        {
            return current.Wrap<WeatherLimits>();
        }

        var info = current.Value;
        return current.Wrap(new WeatherLimits(info.PlanName, info.MaxCities, info.MaxForecastDays, info.AllowsComparison, info.AllowsExport));
    }
}

/// <summary>Weather-specific limits evaluated by Core.</summary>
/// <example><code>var canExport = limits.AllowsExport;</code></example>
public sealed record WeatherLimits(string PlanName, int MaxCities, int MaxForecastDays, bool AllowsComparison, bool AllowsExport);
