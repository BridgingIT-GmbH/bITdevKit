// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.UnitTests.Modules.Core.Domain.Model;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core;

/// <summary>Checks how a city and its domain event use geographic value objects.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CityTests</code></example>
public sealed class CityTests
{
    /// <summary>A missing country code prevents an edit from changing any city details.</summary>
    /// <example><code>tests.ChangeDetails_MissingCountryCode_LeavesCityUnchanged();</code></example>
    [Fact]
    public void ChangeDetails_MissingCountryCode_LeavesCityUnchanged()
    {
        var code = CountryCode.Create("DE").ThrowIfFailed().Value;
        var location = GeoCoordinate.Create(52.52, 13.405).ThrowIfFailed().Value;
        var sut = City.Create("Berlin", code, "Europe/Berlin", location);

        Should.Throw<ArgumentNullException>(() => sut.ChangeDetails("New name", null, "Europe/Berlin", location));

        sut.Name.ShouldBe("Berlin");
        sut.CountryCode.ShouldBe(code);
    }

    /// <summary>A location change preserves the full coordinates recorded at creation.</summary>
    /// <example><code>tests.ChangeDetails_NewLocation_PreservesCreationCoordinates();</code></example>
    [Fact]
    public void ChangeDetails_NewLocation_PreservesCreationCoordinates()
    {
        var countryCode = CountryCode.Create("DE").ThrowIfFailed().Value;
        var original = GeoCoordinate.Create(52.5200123456789, 13.4050123456789).ThrowIfFailed().Value;
        var sut = City.Create("Berlin", countryCode, "Europe/Berlin", original);
        var created = new CityCreatedDomainEvent(sut);
        var replacement = GeoCoordinate.Create(52.5186, 13.3762).ThrowIfFailed().Value;

        var result = sut.ChangeDetails("Berlin", countryCode, "Europe/Berlin", replacement);

        result.IsSuccess.ShouldBeTrue();
        sut.Location.ShouldBe(replacement);
        created.Latitude.ShouldBe(original.Latitude);
        created.Longitude.ShouldBe(original.Longitude);
    }
}
