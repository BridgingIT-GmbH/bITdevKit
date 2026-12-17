// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Core;

/// <summary>
/// Deletes the profile and city follows in Core and schedules subscription cleanup after commit.
/// </summary>
[Command]
[HandlerDatabaseTransaction(contextName: "Core")]
[HandlerTimeout(15000)]
public partial class AdminUserDeleteCommand
{
    public AdminUserDeleteCommand()
    {
    }

    public AdminUserDeleteCommand(string userId)
    {
        this.UserId = userId;
    }

    /// <summary>Gets the user identifier to delete.</summary>
    [ValidateNotEmpty("User ID is required.")]
    [ValidateValidGuid("Invalid user ID format.")]
    public string UserId { get; private set; }

    [Handle]
    private async Task<Result<Unit>> HandleAsync(
        ActiveEntityContext<UserProfile, UserProfileId> profiles,
        ActiveEntityContext<UserCity, UserCityId> cities,
        INotifier notifier,
        CancellationToken cancellationToken)
    {
        // Find user profile
        var profileSpec = new UserProfileByUserSpecification(this.UserId);
        var profileResult = await UserProfile.FindAllAsync(profiles, profileSpec, null, cancellationToken);
        if (profileResult.IsFailure)
        {
            return profileResult.Wrap<Unit>();
        }

        var profile = profileResult.Value.FirstOrDefault();
        if (profile is null)
        {
            return Result<Unit>.Failure("User profile not found.");
        }

        // Delete all user city subscriptions (including soft-deleted)
        var userCitySpec = new Specification<UserCity>(uc => uc.UserId == this.UserId);
        var userCitiesResult = await UserCity.FindAllAsync(cities, userCitySpec, null, cancellationToken);
        if (userCitiesResult.IsFailure)
        {
            return userCitiesResult.Wrap<Unit>();
        }

        foreach (var userCity in userCitiesResult.Value)
        {
            var deleted = await userCity.DeleteAsync(cities, cancellationToken);
            if (deleted.IsFailure)
            {
                return Result<Unit>.Failure(deleted.Messages, deleted.Errors);
            }
        }

        // Delete user profile
        var deleteResult = await profile.DeleteAsync(profiles, cancellationToken);
        if (deleteResult.IsFailure)
        {
            return Result<Unit>.Failure(deleteResult);
        }

        var scheduled = await notifier.PublishAfterCommitAsync(new UserDeletedNotification(this.UserId), cancellationToken: cancellationToken);
        return scheduled.IsSuccess
            ? Result<Unit>.Success(Unit.Value)
            : Result<Unit>.Failure(scheduled.Messages, scheduled.Errors);
    }
}
