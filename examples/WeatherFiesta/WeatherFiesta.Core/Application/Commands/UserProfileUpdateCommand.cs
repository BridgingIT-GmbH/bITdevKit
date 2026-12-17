// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

/// <summary>
/// Updates the current profile or one explicitly selected by an administrator.
/// </summary>
/// <example><code>await requester.SendAsync(new UserProfileUpdateCommand(userId, model));</code></example>
[Command]
[HandlerTimeout(5000)]
public partial class UserProfileUpdateCommand
{
    private readonly string targetUserId;

    /// <summary>Targets the signed-in user for self-service requests.</summary>
    /// <example><code>var request = new UserProfileUpdateCommand { Model = model };</code></example>
    public UserProfileUpdateCommand()
    {
    }

    /// <summary>Targets the user selected on the administrator dashboard.</summary>
    /// <example><code>var request = new UserProfileUpdateCommand(userId, model);</code></example>
    public UserProfileUpdateCommand(string userId, UserProfileUpdateModel model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        this.targetUserId = userId;
        this.Model = model;
    }

    /// <summary>Gets or sets the new display name and email address.</summary>
    /// <example><code>request.Model = new UserProfileUpdateModel { Name = "Lee", Email = "lee@example.org" };</code></example>
    [ValidateNotNull]
    public UserProfileUpdateModel Model { get; set; }

    [Validate]
    private static void Validate(InlineValidator<UserProfileUpdateCommand> validator)
    {
        validator.RuleFor(c => c.Model.Name).NotNull().NotEmpty().MinimumLength(2).MaximumLength(200);
        validator.RuleFor(c => c.Model.Email).NotEmpty();
    }

    [Handle]
    private async Task<Result<UserProfileModel>> HandleAsync(
        ICurrentUserAccessor currentUserAccessor,
        CancellationToken cancellationToken)
    {
        var email = EmailAddress.Create(this.Model.Email);
        if (email.IsFailure)
        {
            return Result<UserProfileModel>.Failure(new ValidationError(email.Messages.FirstOrDefault(), nameof(UserProfileUpdateModel.Email)));
        }

        var userId = this.targetUserId ?? currentUserAccessor.UserId;

        var spec = new UserProfileByUserSpecification(userId);
        var profileResult = await UserProfile.FindAllAsync(spec, null, cancellationToken);
        if (profileResult.IsFailure)
        {
            return profileResult.Wrap<UserProfileModel>();
        }

        var profile = profileResult.Value.FirstOrDefault(p => p.Deleted != true);
        if (profile is null)
        {
            return Result<UserProfileModel>.Failure("User profile not found.");
        }

        profile.UpdateProfile(this.Model.Name, email.Value);

        var result = await profile.UpdateAsync(cancellationToken);
        if (result.IsFailure)
        {
            return result.Wrap<UserProfileModel>();
        }

        return result.Wrap(new UserProfileModel
        {
            Id = profile.Id.Value.ToString(),
            UserId = profile.UserId,
            Email = profile.Email.Value,
            Name = profile.Name,
            TemperatureUnit = profile.TemperatureUnit.Value,
            WindSpeedUnit = profile.WindSpeedUnit.Value,
            CreatedAt = profile.AuditState.CreatedDate.DateTime,
            ConcurrencyVersion = profile.ConcurrencyVersion.ToString()
        });
    }
}

/// <summary>
/// Input model for updating a user profile.
/// </summary>
public class UserProfileUpdateModel
{
    /// <summary>Gets or sets the user's display name.</summary>
    public string Name { get; set; }

    /// <summary>Gets or sets the user's email address.</summary>
    public string Email { get; set; }
}
