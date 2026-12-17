// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests.Presentation;

/// <summary>
/// Integration tests for admin city management endpoints.
/// Exercises the Requester pipeline and SQL Server persistence through HTTP.
/// TestAuthenticationHandler grants CoreAdmin role.
/// </summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AdminEndpointsTests</code></example>
[Trait("Category", "Integration")]
[Collection(WeatherFiestaTestCollection.Name)]
public class AdminEndpointsTests
{
    private readonly HttpClient client;
    private readonly WeatherFiestaApplicationFactory factory;

    public AdminEndpointsTests(WeatherFiestaApplicationFactory factory, ITestOutputHelper output)
    {
        this.factory = factory;
        factory.SetOutput(output);
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        this.client = factory.CreateClient();
    }

    /// <summary>Checks the response when an administrator supplies city coordinates.</summary>
    /// <example><code>await tests.AdminCreateCity_ReturnsCreated();</code></example>
    [Fact]
    public async Task AdminCreateCity_ReturnsCreated()
    {
        // Arrange
        await this.factory.ResetDatabaseAsync();
        var createModel = new AdminCityCreateModel
        {
            Name = "Berlin",
            CountryCode = " de ",
            TimeZone = "Europe/Berlin",
            Latitude = 52.52,
            Longitude = 13.405
        };

        // Act
        var response = await this.client.PostAsJsonAsync("/api/core/admin/cities", createModel);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<CityModel>();
        result.ShouldNotBeNull();
        result.Name.ShouldBe("Berlin");
        result.CountryCode.ShouldBe("DE");
        result.Country.ShouldBe("Germany");
    }

    /// <summary>Rejects out-of-range coordinates before inserting a city.</summary>
    /// <example><code>await tests.AdminCreateCity_InvalidCoordinates_ReturnsBadRequest(91, 0);</code></example>
    [Theory]
    [InlineData(91, 0)]
    [InlineData(0, -181)]
    public async Task AdminCreateCity_InvalidCoordinates_ReturnsBadRequest(double latitude, double longitude)
    {
        var model = new AdminCityCreateModel
        {
            Name = "Berlin", CountryCode = "DE", TimeZone = "Europe/Berlin",
            Latitude = latitude, Longitude = longitude
        };

        var response = await this.client.PostAsJsonAsync("/api/core/admin/cities", model);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>A two-letter code must be assigned in the ISO catalog.</summary>
    /// <example><code>await tests.AdminCreateCity_UnassignedCountryCode_ReturnsBadRequest();</code></example>
    [Fact]
    public async Task AdminCreateCity_UnassignedCountryCode_ReturnsBadRequest()
    {
        var model = new AdminCityCreateModel
        {
            Name = "Berlin", CountryCode = "XX", TimeZone = "Europe/Berlin", Latitude = 52.52, Longitude = 13.405
        };

        var response = await this.client.PostAsJsonAsync("/api/core/admin/cities", model);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>Checks that the API rejects incomplete city details.</summary>
    /// <example><code>await tests.AdminCreateCity_WhenValidationFails_ReturnsBadRequest();</code></example>
    [Fact]
    public async Task AdminCreateCity_WhenValidationFails_ReturnsBadRequest()
    {
        // Arrange — missing required fields triggers validation error
        var createModel = new AdminCityCreateModel
        {
            Name = "X", // too short (min 2)
            CountryCode = "D", // not 2 chars
            TimeZone = "Europe/Berlin"
        };

        // Act
        var response = await this.client.PostAsJsonAsync("/api/core/admin/cities", createModel);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AdminListCities_ReturnsOk()
    {
        // Arrange — database already seeded with cities

        // Act
        var response = await this.client.GetAsync("/api/core/admin/cities");

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var cities = await response.Content.ReadFromJsonAsync<List<AdminCityModel>>();
        cities.ShouldNotBeNull();
        cities.ShouldNotBeEmpty();
        cities.ShouldContain(c => c.Name == "London");
        cities.ShouldContain(c => c.Name == "Paris");
    }

    /// <summary>Both dashboard tables display the seeded city's latitude before its longitude.</summary>
    /// <example><code>await tests.Dashboard_CityCoordinates_DisplayInDegrees("/_bdk/dashboard/app/core/content");</code></example>
    [Theory]
    [InlineData("/_bdk/dashboard/app/core/content")]
    [InlineData("/_bdk/dashboard/app/core/cities/content")]
    public async Task Dashboard_CityCoordinates_DisplayInDegrees(string path)
    {
        var html = await this.client.GetStringAsync(path);

        html.ShouldContain("51.5074, -0.1278");
    }

    /// <summary>Shows humidity and cloud cover in percent units with one decimal place.</summary>
    /// <example><code>await tests.Dashboard_WeatherPercentages_DisplayInPercentUnits();</code></example>
    [Fact]
    public async Task Dashboard_WeatherPercentages_DisplayInPercentUnits()
    {
        var html = await this.client.GetStringAsync($"/_bdk/dashboard/app/core/content?cityId={TestData.LondonCityGuid}");

        html.ShouldContain(">82.3%</div>");
        html.ShouldContain(">90.5% cloud cover</div>");
    }

    [Fact]
    public async Task AdminGetCity_ReturnsOk()
    {
        // Arrange
        var cityId = TestData.LondonCityGuid.ToString();

        // Act
        var response = await this.client.GetAsync($"/api/core/admin/cities/{cityId}/subscriptions");

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var subscriptions = await response.Content.ReadFromJsonAsync<List<AdminCitySubscriptionModel>>();
        subscriptions.ShouldNotBeNull();
        subscriptions.ShouldNotBeEmpty();
    }

    /// <summary>Rejects a city edit with an unassigned code before applying any changes.</summary>
    /// <example><code>await tests.AdminUpdateCity_InvalidCountryCode_LeavesCityUnchanged();</code></example>
    [Fact]
    public async Task AdminUpdateCity_InvalidCountryCode_LeavesCityUnchanged()
    {
        var cityId = TestData.LondonCityGuid.ToString();
        var model = new AdminCityUpdateModel
        {
            Name = "London Updated", CountryCode = "ZZ", TimeZone = "Europe/London",
            Latitude = 51.5074, Longitude = -0.1278
        };

        var response = await this.client.PutAsJsonAsync($"/api/core/admin/cities/{cityId}", model);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var cities = await this.client.GetFromJsonAsync<List<AdminCityModel>>("/api/core/admin/cities");
        var persisted = cities.Single(city => city.Id == cityId);
        persisted.Name.ShouldBe("London");
        persisted.CountryCode.ShouldBe("GB");
        persisted.Country.ShouldBe("United Kingdom");
    }

    /// <summary>Checks that both the response and a fresh listing reflect changed coordinates and country.</summary>
    /// <example><code>await tests.AdminUpdateCity_ReturnsOk();</code></example>
    [Fact]
    public async Task AdminUpdateCity_ReturnsOk()
    {
        // Arrange
        await this.factory.ResetDatabaseAsync();
        var cityId = TestData.LondonCityGuid.ToString();
        var updateModel = new AdminCityUpdateModel
        {
            Name = "London Updated",
            CountryCode = "ca",
            TimeZone = "America/Toronto",
            Latitude = 42.9849123456789,
            Longitude = -81.2453123456789
        };

        // Act
        var response = await this.client.PutAsJsonAsync($"/api/core/admin/cities/{cityId}", updateModel);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<CityModel>();
        result.ShouldNotBeNull();
        result.Name.ShouldBe("London Updated");
        result.CountryCode.ShouldBe("CA");
        result.Country.ShouldBe("Canada");
        result.Latitude.ShouldBe(updateModel.Latitude);
        result.Longitude.ShouldBe(updateModel.Longitude);

        var cities = await this.client.GetFromJsonAsync<List<AdminCityModel>>("/api/core/admin/cities");
        var persisted = cities.Single(city => city.Id == cityId);
        persisted.CountryCode.ShouldBe("CA");
        persisted.Country.ShouldBe("Canada");
        persisted.Latitude.ShouldBe(updateModel.Latitude);
        persisted.Longitude.ShouldBe(updateModel.Longitude);
    }

    [Fact]
    public async Task AdminDeleteCity_ReturnsNoContent()
    {
        // Arrange
        await this.factory.ResetDatabaseAsync();
        var cityId = TestData.LondonCityGuid.ToString();

        // Act
        var response = await this.client.DeleteAsync($"/api/core/admin/cities/{cityId}");

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task AdminIngestCity_ReturnsNoContent()
    {
        // Arrange
        var cityId = TestData.LondonCityGuid.ToString();

        // Act
        var response = await this.client.PostAsync(
            $"/api/core/admin/cities/{cityId}/ingest", null);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task AdminResetWeather_ReturnsNoContent()
    {
        // Arrange
        var cityId = TestData.LondonCityGuid.ToString();

        // Act
        var response = await this.client.DeleteAsync(
            $"/api/core/admin/cities/{cityId}/weather");

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }
}
