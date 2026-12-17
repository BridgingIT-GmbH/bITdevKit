// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;

/// <summary>
/// Represents a user's profile with display information and weather unit preferences.
/// </summary>
/// <example><code>var profile = UserProfile.Create(userId, EmailAddress.Create("lee@example.org").ThrowIfFailed().Value, "Lee");</code></example>
[DebuggerDisplay("Id={Id}, UserId={UserId}, Email={Email}, Name={Name}")]
[TypedEntityId<Guid>]
public class UserProfile : ActiveEntity<UserProfile, UserProfileId>, IAuditable, IConcurrency, ISoftDeletable
{
    /// <summary>Gets or sets the user identifier.</summary>
    public string UserId { get; set; }

    /// <summary>Gets the user's validated email address.</summary>
    /// <example><code>var address = profile.Email.Value;</code></example>
    public EmailAddress Email { get; private set; }

    /// <summary>Gets or sets the user's display name.</summary>
    public string Name { get; set; }

    /// <summary>Gets or sets the preferred temperature unit.</summary>
    public TemperatureUnit TemperatureUnit { get; set; }

    /// <summary>Gets or sets the preferred wind speed unit.</summary>
    public WindSpeedUnit WindSpeedUnit { get; set; }

    /// <summary>Gets or sets the audit state tracking creation, updates, and soft deletes.</summary>
    public AuditState AuditState { get; set; } = new();

    /// <inheritdoc />
    public bool? Deleted => this.AuditState?.Deleted;

    /// <inheritdoc />
    public void SetDeleted(bool value = true)
    {
        this.AuditState ??= new AuditState();
        if (value)
        {
            this.AuditState.SetDeleted();
        }
        else
        {
            this.AuditState.SetUndeleted();
        }
    }

    /// <summary>Gets or sets the concurrency version for optimistic concurrency control.</summary>
    public Guid ConcurrencyVersion { get; set; }

    private UserProfile() { } // EF Core

    /// <summary>
    /// Creates a new <see cref="UserProfile"/> instance with default unit preferences.
    /// </summary>
    /// <param name="userId">The user identifier.</param>
    /// <param name="email">The user's email address.</param>
    /// <param name="name">The user's display name.</param>
    /// <returns>A new <see cref="UserProfile"/> instance.</returns>
    /// <example><code>var profile = UserProfile.Create(userId, email, "Lee");</code></example>
    public static UserProfile Create(string userId, EmailAddress email, string name)
    {
        ArgumentNullException.ThrowIfNull(email);

        return new UserProfile
        {
            UserId = userId,
            Email = email,
            Name = name,
            TemperatureUnit = TemperatureUnit.Celsius,
            WindSpeedUnit = WindSpeedUnit.Kmh
        };
    }

    /// <summary>
    /// Updates the user's display name and email address.
    /// </summary>
    /// <param name="name">The new display name.</param>
    /// <param name="email">The new email address.</param>
    /// <example><code>profile.UpdateProfile("Lee Park", email);</code></example>
    public void UpdateProfile(string name, EmailAddress email)
    {
        ArgumentNullException.ThrowIfNull(email);

        this.Name = name;
        this.Email = email;
    }

    /// <summary>
    /// Updates the user's unit preferences for temperature and wind speed display.
    /// </summary>
    /// <param name="temperatureUnit">The preferred temperature unit.</param>
    /// <param name="windSpeedUnit">The preferred wind speed unit.</param>
    public void UpdatePreferences(TemperatureUnit temperatureUnit, WindSpeedUnit windSpeedUnit)
    {
        this.TemperatureUnit = temperatureUnit;
        this.WindSpeedUnit = windSpeedUnit;
    }

    /// <summary>
    /// Soft-deletes this user profile.
    /// </summary>
    public void SoftDelete()
    {
        this.AuditState.SetDeleted("user");
    }
}
