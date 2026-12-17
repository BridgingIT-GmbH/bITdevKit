// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

/// <summary>Lists the WeatherFiesta profiles an administrator can manage.</summary>
/// <example><code>var profiles = await requester.SendAsync(new AdminUserProfilesQuery());</code></example>
[Query]
[HandlerTimeout(5000)]
public partial class AdminUserProfilesQuery
{
    [Handle]
    private async Task<Result<List<AdminUserProfile>>> HandleAsync(CancellationToken cancellationToken)
    {
        var profiles = await UserProfile.FindAllAsync(null, cancellationToken);
        if (profiles.IsFailure)
        {
            return profiles.Wrap<List<AdminUserProfile>>();
        }

        return profiles.Wrap(profiles.Value
            .Where(profile => profile.Deleted != true)
            .Select(profile => new AdminUserProfile(profile.UserId, profile.Name, profile.Email.Value))
            .ToList());
    }
}

/// <summary>Identifies an application profile by the user ID shared with Subscriptions.</summary>
/// <example><code>var profile = new AdminUserProfile(userId, "Lee", "lee@example.org");</code></example>
public sealed record AdminUserProfile(string UserId, string Name, string Email);
