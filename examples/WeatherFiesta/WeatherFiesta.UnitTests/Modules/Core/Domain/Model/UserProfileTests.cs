// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.UnitTests.Modules.Core.Domain.Model;

using BridgingIT.DevKit.Domain.Model;

/// <summary>Checks that profiles always have a validated email address.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~UserProfileTests</code></example>
public sealed class UserProfileTests
{
    /// <summary>A profile requires an address at creation.</summary>
    /// <example><code>tests.Create_MissingEmail_RejectsProfile();</code></example>
    [Fact]
    public void Create_MissingEmail_RejectsProfile()
    {
        Should.Throw<ArgumentNullException>(() => UserProfile.Create("user-1", null, "Lee"));
    }

    /// <summary>A missing address cannot leave a profile partially updated.</summary>
    /// <example><code>tests.UpdateProfile_MissingEmail_PreservesNameAndAddress();</code></example>
    [Fact]
    public void UpdateProfile_MissingEmail_PreservesNameAndAddress()
    {
        var email = EmailAddress.Create("lee@example.org").ThrowIfFailed().Value;
        var sut = UserProfile.Create("user-1", email, "Lee");

        Should.Throw<ArgumentNullException>(() => sut.UpdateProfile("Lee Park", null));

        sut.Name.ShouldBe("Lee");
        sut.Email.ShouldBe(email);
    }
}
