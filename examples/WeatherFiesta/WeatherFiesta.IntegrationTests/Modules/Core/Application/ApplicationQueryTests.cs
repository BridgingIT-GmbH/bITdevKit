// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests.Application;

using BridgingIT.DevKit.Domain.Model;
using Microsoft.Data.SqlClient;

/// <summary>
/// Direct query handler tests using IRequester.SendAsync with SQL Server EF Core.
/// Tests the full pipeline (validation, retry, timeout) without HTTP.
/// </summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ApplicationQueryTests</code></example>
[Trait("Category", "Integration")]
[Collection(WeatherFiestaSqlServerCollection.Name)]
public class ApplicationQueryTests : IAsyncLifetime
{
    private readonly WeatherFiestaApplicationTestHost testHost;
    private IRequester requester;

    public ApplicationQueryTests(WeatherFiestaSqlServerFixture fixture, ITestOutputHelper output)
    {
        var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"WeatherFiesta_{Guid.NewGuid():N}"
        }.ConnectionString;

        this.testHost = new WeatherFiestaApplicationTestHost(connectionString, output);
    }

    public async Task InitializeAsync()
    {
        this.testHost.Build();
        await this.testHost.ResetDatabaseAsync();
        this.requester = this.testHost.Requester;
    }

    public async Task DisposeAsync()
    {
        await this.testHost.DisposeAsync();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // UserCitiesQuery
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UserCitiesQuery_WhenCitiesExist_ReturnsSuccess()
    {
        // Arrange — seeded with London subscription

        // Act
        var result = await this.requester.SendAsync(new UserCitiesQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.ShouldNotBeEmpty();
        result.Value.ShouldContain(c => c.CityId == TestData.LondonCityGuid.ToString());
        result.Value.Single(c => c.CityId == TestData.LondonCityGuid.ToString()).LastUpdatedText.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task UserCitiesQuery_WhenNoCities_ReturnsEmpty()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        // Unsubscribe from London
        await this.requester.SendAsync(
            new CityUnsubscribeCommand(TestData.LondonCityGuid.ToString()));

        // Act
        var result = await this.requester.SendAsync(new UserCitiesQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeEmpty();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CityWeatherQuery
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Maps stored current, daily and hourly readings to numeric Celsius values.</summary>
    /// <example><code>await tests.CityWeatherQuery_WhenSubscribed_ReturnsSuccess();</code></example>
    [Fact]
    public async Task CityWeatherQuery_WhenSubscribed_ReturnsSuccess()
    {
        // Arrange
        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var forecast = await dbContext.WeatherForecasts.SingleAsync();
        forecast.HourlyForecasts.Add(new HourlyForecast
        {
            Hour = 6,
            Temperature = Temperature.FromCelsius(12.3456789012).ThrowIfFailed().Value,
            ApparentTemperature = Temperature.FromCelsius(9.987654321).ThrowIfFailed().Value,
            RelativeHumidity = Percentage.FromPercent(73.125m).ThrowIfFailed().Value,
            CloudCover = Percentage.FromPercent(27.5m).ThrowIfFailed().Value
        });
        await dbContext.SaveChangesAsync();

        // Act
        var result = await this.requester.SendAsync(
            new CityWeatherQuery(TestData.LondonCityGuid.ToString()));

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.ForecastPeriod.ShouldNotBeNullOrWhiteSpace();
        result.Value.CurrentWeather.LastUpdatedText.ShouldNotBeNullOrWhiteSpace();
        result.Value.Forecasts.ShouldNotBeEmpty();
        result.Value.CurrentWeather.Temperature.ShouldBe(16);
        result.Value.CurrentWeather.Humidity.ShouldBe(82.25m);
        result.Value.CurrentWeather.CloudCover.ShouldBe(90.5m);
        result.Value.CurrentWeather.ApparentTemperature.ShouldBe(14);
        var day = result.Value.Forecasts[0];
        day.TemperatureMax.ShouldBe(17);
        day.TemperatureMin.ShouldBe(11);
        day.ApparentTemperatureMax.ShouldBe(15);
        day.ApparentTemperatureMin.ShouldBe(9);
        day.HourlyForecasts.Single().Temperature.ShouldBe(12.3456789012);
        day.HourlyForecasts.Single().ApparentTemperature.ShouldBe(9.987654321);
        day.HourlyForecasts.Single().RelativeHumidity.ShouldBe(73.125m);
        day.HourlyForecasts.Single().CloudCover.ShouldBe(27.5m);
        day.DaylightPeriod.ShouldNotBeNullOrWhiteSpace();
        result.Value.Forecasts[0].DaylightDurationText.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task CityWeatherQuery_WhenNotSubscribed_ReturnsFailure()
    {
        // Arrange — Berlin not subscribed
        var query = new CityWeatherQuery(TestData.BerlinCityGuid.ToString());

        // Act
        var result = await this.requester.SendAsync(query);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // DashboardQuery
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DashboardQuery_WhenCitiesExist_ReturnsSuccess()
    {
        // Arrange

        // Act
        var result = await this.requester.SendAsync(new DashboardQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.Cities.ShouldNotBeEmpty();
        result.Value.PrimaryCity.ShouldNotBeNull();
        result.Value.PrimaryCity.LastUpdatedText.ShouldNotBeNullOrWhiteSpace();
        result.Value.NextBusinessDayReport.ShouldNotBeNull();
        result.Value.NextBusinessDayReport.ReportType.ShouldBe(WeatherReportType.NextBusinessDay.ToString());
    }

    [Fact]
    public async Task DashboardQuery_WhenNoCities_ReturnsEmpty()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        await this.requester.SendAsync(
            new CityUnsubscribeCommand(TestData.LondonCityGuid.ToString()));

        // Act
        var result = await this.requester.SendAsync(new DashboardQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.Cities.ShouldBeEmpty();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // UserProfileQuery
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UserProfileQuery_WhenProfileExists_ReturnsSuccess()
    {
        // Arrange

        // Act
        var result = await this.requester.SendAsync(new UserProfileQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.Name.ShouldBe("Test User");
        result.Value.Email.ShouldBe("test@example.com");
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // UserSubscriptionQuery
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UserSubscriptionQuery_WhenSubscriptionExists_ReturnsSuccess()
    {
        // Arrange

        // Act
        var result = await this.requester.SendAsync(new UserSubscriptionQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.Plan.ShouldBe("Free");
        result.Value.Status.ShouldBe("Active");
        result.Value.UserId.ShouldBe(TestData.TestUserId);
    }

    [Fact]
    public async Task UserSubscriptionQuery_WhenNoSubscription_AutoCreatesFree()
    {
        // Arrange — user without subscription
        await this.testHost.ResetDatabaseAsync();
        // Delete the seeded subscription directly from DB
        using var scope = this.testHost.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        var subs = db.UserSubscriptions.Where(s => s.UserId == TestData.TestUserId).ToList();
        db.UserSubscriptions.RemoveRange(subs);
        await db.SaveChangesAsync();

        // Act
        var result = await this.requester.SendAsync(new UserSubscriptionQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.Plan.ShouldBe("Free");
    }

    [Fact]
    public async Task UserSubscriptionQuery_WhenSubscriptionSoftDeleted_ReactivatesWithoutDuplicate()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        await this.SetSubscriptionPlanAsync(SubscriptionPlan.Basic);
        await this.SoftDeleteSubscriptionAsync();

        // Act
        var result = await this.requester.SendAsync(new UserSubscriptionQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.Plan.ShouldBe("Basic");

        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        var subscriptions = dbContext.UserSubscriptions.Where(s => s.UserId == TestData.TestUserId).ToList();
        subscriptions.Count.ShouldBe(1);
        subscriptions.Single().AuditState.IsDeleted().ShouldBeFalse();
        subscriptions.Single().Status.ShouldBe(SubscriptionStatus.Active);
        subscriptions.Single().EndDate.ShouldBeNull();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // AdminCitiesQuery
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AdminCitiesQuery_WhenCitiesExist_ReturnsSuccess()
    {
        // Arrange

        // Act
        var result = await this.requester.SendAsync(new AdminCitiesQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.ShouldNotBeEmpty();
        result.Value.ShouldContain(c => c.Name == "London");
        result.Value.ShouldContain(c => c.Name == "Paris");
    }

    [Fact]
    public async Task AdminCitiesQuery_IncludesSubscriptionCount()
    {
        // Arrange

        // Act
        var result = await this.requester.SendAsync(new AdminCitiesQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        var london = result.Value.FirstOrDefault(c => c.Name == "London");
        london.ShouldNotBeNull();
        london.SubscriptionCount.ShouldBeGreaterThanOrEqualTo(1);
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // AdminUserSubscriptionsQuery
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AdminSubscriptionsQuery_WhenSubscriptionsExist_ReturnsSuccess()
    {
        // Arrange

        // Act
        var result = await this.requester.SendAsync(new AdminUserSubscriptionsQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.ShouldNotBeEmpty();
        result.Value.ShouldContain(s => s.UserId == TestData.TestUserId);
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // AdminUserSubscriptionQuery
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AdminSubscriptionQuery_WhenUserExists_ReturnsSuccess()
    {
        // Arrange
        var query = new AdminUserSubscriptionQuery
        {
            UserId = TestData.TestUserId
        };

        // Act
        var result = await this.requester.SendAsync(query);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.Plan.ShouldBe("Free");
    }

    [Fact]
    public async Task AdminSubscriptionQuery_WhenUserNotFound_ReturnsFailure()
    {
        // Arrange
        var query = new AdminUserSubscriptionQuery
        {
            UserId = Guid.NewGuid().ToString()
        };

        // Act
        var result = await this.requester.SendAsync(query);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CitySuggestionQuery
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Checks the suggestions returned for a matching city.</summary>
    /// <example><code>await tests.CitySuggestionQuery_WhenResultsFound_ReturnsSuccess();</code></example>
    [Fact]
    public async Task CitySuggestionQuery_WhenResultsFound_ReturnsSuccess()
    {
        // Arrange
        this.testHost.GeocodingClient
            .SearchCitiesAsync("London", "GB", Arg.Any<CancellationToken>())
            .Returns(new GeocodingResponseModel
            {
                Results =
                [
                    new()
                    {
                        Name = "London", Country = "United Kingdom", CountryCode = "GB",
                        Latitude = 51.5, Longitude = -0.1,
                        TimeZone = "Europe/London", ExternalId = 2643743
                    }
                ]
            });

        var query = new CitySuggestionQuery("London", "GB");

        // Act
        var result = await this.requester.SendAsync(query);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeEmpty();
        result.Value[0].Name.ShouldBe("London");
    }

    [Fact]
    public async Task CitySuggestionQuery_WhenNoResults_ReturnsEmpty()
    {
        // Arrange
        this.testHost.GeocodingClient
            .SearchCitiesAsync("xyznonexistent", null, Arg.Any<CancellationToken>())
            .Returns(new GeocodingResponseModel { Results = [] });

        var query = new CitySuggestionQuery("xyznonexistent");

        // Act
        var result = await this.requester.SendAsync(query);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeEmpty();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CityAlertsQuery
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Only heat alerts carry the Celsius reading that triggered the alert.</summary>
    /// <example><code>await tests.CityAlertsQuery_HeatAndWind_MapsOptionalTemperature();</code></example>
    [Fact]
    public async Task CityAlertsQuery_HeatAndWind_MapsOptionalTemperature()
    {
        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var weather = await dbContext.CurrentWeathers.SingleAsync();
        weather.Temperature = Temperature.FromCelsius(40.0123456789).ThrowIfFailed().Value;
        weather.WindSpeed = 85m;
        await dbContext.SaveChangesAsync();

        var result = await this.requester.SendAsync(new CityAlertsQuery());

        result.IsSuccess.ShouldBeTrue();
        var alerts = result.Value.Single().Alerts;
        alerts.Single(a => a.Type == AlertType.ExtremeHeat.Value).Temperature.ShouldBe(40.0123456789);
        alerts.Single(a => a.Type == AlertType.SevereWind.Value).Temperature.ShouldBeNull();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CityCompareQuery (subscription plan enforcement)
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CityCompareQuery_WhenFreePlan_ReturnsFailure()
    {
        // Arrange - Free plan does not allow comparison
        var query = new CityCompareQuery
        {
            CityIds =
            [
                TestData.LondonCityGuid.ToString(),
                TestData.ParisCityGuid.ToString()
            ]
        };

        // Act
        var result = await this.requester.SendAsync(query);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CityExportQuery (subscription plan enforcement)
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CityExportQuery_WhenFreePlan_ReturnsFailure()
    {
        // Arrange - Free plan does not allow export

        // Act
        var result = await this.requester.SendAsync(new CityExportQuery());

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    /// <summary>Checks that the export includes the display name for the city's country code.</summary>
    /// <example><code>await tests.CityExportQuery_WhenPlanAllowsExport_ReturnsSuccess();</code></example>
    [Fact]
    public async Task CityExportQuery_WhenPlanAllowsExport_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        await this.SetSubscriptionPlanAsync(SubscriptionPlan.Basic);

        // Act
        var result = await this.requester.SendAsync(new CityExportQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.CsvContent.ShouldContain("\"London\",\"United Kingdom\",16,14,82.25,51,");
    }

    [Fact]
    public async Task CityExportQuery_WhenSubscriptionSoftDeleted_ReactivatesWithoutDuplicate()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        await this.SetSubscriptionPlanAsync(SubscriptionPlan.Basic);
        await this.SoftDeleteSubscriptionAsync();

        // Act
        var result = await this.requester.SendAsync(new CityExportQuery());

        // Assert
        result.IsSuccess.ShouldBeTrue();

        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        var subscriptions = dbContext.UserSubscriptions.Where(s => s.UserId == TestData.TestUserId).ToList();
        subscriptions.Count.ShouldBe(1);
        subscriptions.Single().AuditState.IsDeleted().ShouldBeFalse();
        subscriptions.Single().Status.ShouldBe(SubscriptionStatus.Active);
        subscriptions.Single().EndDate.ShouldBeNull();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CityWeatherQuery (forecast days clamping)
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CityWeatherQuery_WhenForecastDaysExceedPlanLimit_ClampsForecasts()
    {
        // Arrange - Free plan max 7 forecast days
        await this.testHost.ResetDatabaseAsync();
        await this.SeedLondonForecastsAsync(16);

        // Act
        var result = await this.requester.SendAsync(
            new CityWeatherQuery(TestData.LondonCityGuid.ToString(), forecastDays: 16));

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.Forecasts.Count.ShouldBeLessThanOrEqualTo(7);
    }

    [Fact]
    public async Task CityWeatherQuery_WhenRangeIsProvided_FiltersForecastsByPeriod()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        await this.SeedLondonForecastsAsync(5);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var period = new DateOnlyRange(today.AddDays(1), today.AddDays(3));

        // Act
        var result = await this.requester.SendAsync(
            new CityWeatherQuery(TestData.LondonCityGuid.ToString(), period.ToIsoRangeString()));

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ForecastPeriod.ShouldBe(period.ToIsoRangeString());
        result.Value.Forecasts.Count.ShouldBe(2);
        result.Value.Forecasts.All(forecast => period.Contains(forecast.ForecastDate)).ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CityRecommendationsQuery
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CityRecommendationsQuery_WhenSubscribed_ReturnsSuccess()
    {
        // Arrange
        var query = new CityRecommendationsQuery(TestData.LondonCityGuid.ToString());

        // Act
        var result = await this.requester.SendAsync(query);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.CityId.ShouldBe(TestData.LondonCityGuid.ToString());
    }

    [Fact]
    public async Task CityRecommendationsQuery_WhenNotSubscribed_ReturnsFailure()
    {
        // Arrange
        var query = new CityRecommendationsQuery(TestData.BerlinCityGuid.ToString());

        // Act
        var result = await this.requester.SendAsync(query);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // Helpers
    // ──────────────────────────────────────────────────────────────────────────────

    private async Task SetSubscriptionPlanAsync(SubscriptionPlan plan)
    {
        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        var subscription = dbContext.UserSubscriptions.Single(s => s.UserId == TestData.TestUserId);
        var billingCycle = plan == SubscriptionPlan.Free
            ? SubscriptionBillingCycle.Never
            : SubscriptionBillingCycle.Monthly;

        subscription.ChangePlan(plan, billingCycle);
        await dbContext.SaveChangesAsync();
    }

    private async Task SoftDeleteSubscriptionAsync()
    {
        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        var subscription = dbContext.UserSubscriptions.Single(s => s.UserId == TestData.TestUserId);
        subscription.AuditState.SetDeleted("test", "soft-delete subscription");
        await dbContext.SaveChangesAsync();
    }

    private async Task SeedLondonForecastsAsync(int count)
    {
        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var londonId = CityId.Create(TestData.LondonCityGuid);

        // Remove existing London forecasts to avoid duplicates
        var existing = dbContext.WeatherForecasts.Where(f => f.CityId == londonId).ToList();
        dbContext.WeatherForecasts.RemoveRange(existing);

        // Seed forecasts for today through count-1 days
        for (var i = 0; i < count; i++)
        {
            var forecast = WeatherForecast.Create(londonId);
            forecast.ForecastDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(i));
            forecast.DayWeatherCode = 0;
            forecast.TemperatureMax = Temperature.FromCelsius(20 + i).ThrowIfFailed().Value;
            forecast.TemperatureMin = Temperature.FromCelsius(12 + i).ThrowIfFailed().Value;
            forecast.ApparentTemperatureMax = Temperature.FromCelsius(18 + i).ThrowIfFailed().Value;
            forecast.ApparentTemperatureMin = Temperature.FromCelsius(10 + i).ThrowIfFailed().Value;
            forecast.PrecipitationSum = 0m;
            forecast.PrecipitationProbabilityMax = 10;
            forecast.WindSpeedMax = 15m;
            forecast.WindGustsMax = 25m;
            forecast.DominantWindDirection = 180;
            forecast.UvIndexMax = 5m;
            forecast.SunshineDurationSeconds = 28800;
            forecast.DaylightDurationSeconds = 57600;
            forecast.Sunrise = DateTime.UtcNow.Date.AddHours(5);
            forecast.Sunset = DateTime.UtcNow.Date.AddHours(21);
            forecast.RetrievedAt = DateTime.UtcNow;
            dbContext.WeatherForecasts.Add(forecast);
        }

        await dbContext.SaveChangesAsync();
    }
}
