// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

/// <summary>Checks the current user's weather forecast export permission.</summary>
/// <example><code>var result = await requester.SendAsync(new ForecastExportAccessQuery());</code></example>
[Query]
public partial class ForecastExportAccessQuery
{
    [Handle]
    private async Task<Result<bool>> HandleAsync(WeatherAccessService access, CancellationToken cancellationToken)
    {
        var limits = await access.GetCurrentAsync(cancellationToken);
        if (limits.IsFailure)
        {
            return limits.Wrap<bool>();
        }

        var allowed = Rule.Check(new SubscriptionExportAllowedRule(limits.Value));
        return allowed.IsSuccess ? Result<bool>.Success(true) : Result<bool>.Failure(allowed.Messages, allowed.Errors);
    }
}
