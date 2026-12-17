// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests.Modules.Core.Domain.Model;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Subscriptions;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests;
using Microsoft.Data.SqlClient;

/// <summary>
/// SQL Server-backed integration tests for ActiveEntity persistence across WeatherFiesta domain entities.
/// </summary>
/// <example><code>await tests.UserCity_InsertUpdateSoftDeleteAndReactivate_PersistsAuditAndOrderingState();</code></example>
[Collection(WeatherFiestaSqlServerCollection.Name)]
public sealed class ActiveEntitySqlServerTests(WeatherFiestaSqlServerFixture fixture)
{
    /// <summary>Checks that SQL Server preserves both components of a replacement coordinate at double precision.</summary>
    /// <example><code>await tests.City_InsertFindAndUpdate_PersistsScalarAndValueObjectState();</code></example>
    [Fact]
    public async Task City_InsertFindAndUpdate_PersistsScalarAndValueObjectState()
    {
        // Arrange
        await using var serviceProvider = await this.CreateServiceProviderAsync();
        var city = CreateCity("London", " gb ", "Europe/London", 2643743, 11m);

        // Act - insert and find by specification
        var insertResult = await city.InsertAsync();
        var foundResult = await City.FindOneAsync(new CityByExternalIdSpecification(2643743));

        // Assert - inserted state persisted
        insertResult.IsSuccess.ShouldBeTrue(string.Join("; ", insertResult.Errors.Select(e => e.Message)));
        foundResult.IsSuccess.ShouldBeTrue(string.Join("; ", foundResult.Errors.Select(e => e.Message)));
        foundResult.Value.Name.ShouldBe("London");
        foundResult.Value.CountryCode.ShouldBe(CountryCode.Create("GB").ThrowIfFailed().Value);
        foundResult.Value.CountryCode.Name.ShouldBe("United Kingdom");
        foundResult.Value.Location.ShouldBe(city.Location);
        foundResult.Value.Elevation.ShouldBe(11m);

        // Act - update detached entity returned by ActiveEntity
        var location = GeoCoordinate.Create(51.5074123456789, -0.1278123456789).ThrowIfFailed().Value;
        foundResult.Value.ChangeDetails(
            "London City",
            foundResult.Value.CountryCode,
            "Europe/London",
            location,
            15m);
        var updateResult = await foundResult.Value.UpdateAsync();

        // Assert - updated state persisted in SQL Server
        updateResult.IsSuccess.ShouldBeTrue(string.Join("; ", updateResult.Errors.Select(e => e.Message)));
        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var persisted = await dbContext.Cities.SingleAsync(c => c.Id == city.Id);
        persisted.Name.ShouldBe("London City");
        persisted.CountryCode.Value.ShouldBe("GB");
        persisted.Location.ShouldBe(location);
        persisted.Elevation.ShouldBe(15m);
    }

    /// <summary>Verifies that ActiveEntity hides a deleted city subscription and that reactivation preserves its identity and order.</summary>
    /// <example><code>await tests.UserCity_InsertUpdateSoftDeleteAndReactivate_PersistsAuditAndOrderingState();</code></example>
    [Fact]
    public async Task UserCity_InsertUpdateSoftDeleteAndReactivate_PersistsAuditAndOrderingState()
    {
        // Arrange
        await using var serviceProvider = await this.CreateServiceProviderAsync();
        var city = await SeedCityAsync(serviceProvider);
        var userCity = UserCity.Create(TestData.TestUserId, city.Id, isPrimary: true, displayOrder: 0);

        // Act - insert and update ordering flags
        var insertResult = await userCity.InsertAsync();
        insertResult.IsSuccess.ShouldBeTrue(string.Join("; ", insertResult.Errors.Select(e => e.Message)));
        var foundResult = await UserCity.FindOneAsync(new UserCityByUserAndCitySpecification(TestData.TestUserId, city.Id));
        foundResult.IsSuccess.ShouldBeTrue(string.Join("; ", foundResult.Errors.Select(e => e.Message)));
        foundResult.Value.SetPrimary(false);
        foundResult.Value.SetDisplayOrder(5);
        var updateResult = await foundResult.Value.UpdateAsync();

        // Assert - update persisted
        updateResult.IsSuccess.ShouldBeTrue(string.Join("; ", updateResult.Errors.Select(e => e.Message)));
        using (var scope = serviceProvider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var persisted = await dbContext.UserCities.SingleAsync(uc => uc.Id == userCity.Id);
            persisted.IsPrimary.ShouldBeFalse();
            persisted.DisplayOrder.ShouldBe(5);
        }

        // Act - a regular ActiveEntity read hides the soft-deleted row.
        foundResult.Value.SoftDelete("test");
        var softDeleteResult = await foundResult.Value.UpdateAsync();
        var activeSubscriptions = await UserCity.FindAllAsync(new UserCitiesByUserSpecification(TestData.TestUserId));
        var lookup = new UserCityByUserAndCityIncludingDeletedSpecification(TestData.TestUserId, city.Id);
        var hidden = await UserCity.FindOneAsync(lookup);

        // Assert - soft delete persisted and query filters respect it
        softDeleteResult.IsSuccess.ShouldBeTrue(string.Join("; ", softDeleteResult.Errors.Select(e => e.Message)));
        activeSubscriptions.IsSuccess.ShouldBeTrue();
        activeSubscriptions.Value.ShouldBeEmpty();
        hidden.HasError<NotFoundError>().ShouldBeTrue();

        // Act - the reactivation path deliberately loads the retained row.
        await using var reactivationScope = serviceProvider.CreateAsyncScope();
        var subscriptions = reactivationScope.ServiceProvider.GetRequiredService<IGenericRepository<UserCity>>();
        var deletedResult = await subscriptions.FindOneResultAsync(lookup);
        deletedResult.IsSuccess.ShouldBeTrue();
        deletedResult.Value.AuditState.IsDeleted().ShouldBeTrue();
        var deletedVersion = deletedResult.Value.ConcurrencyVersion;
        deletedResult.Value.Reactivate();
        deletedResult.Value.SetPrimary(true);
        var reactivateResult = await subscriptions.UpdateResultAsync(deletedResult.Value);

        // Assert
        reactivateResult.IsSuccess.ShouldBeTrue(string.Join("; ", reactivateResult.Errors.Select(e => e.Message)));
        var reactivated = await UserCity.FindOneAsync(new UserCityByUserAndCitySpecification(TestData.TestUserId, city.Id));
        reactivated.IsSuccess.ShouldBeTrue();
        reactivated.Value.Id.ShouldBe(userCity.Id);
        reactivated.Value.AuditState.IsDeleted().ShouldBeFalse();
        reactivated.Value.IsPrimary.ShouldBeTrue();
        reactivated.Value.DisplayOrder.ShouldBe(5);
        reactivated.Value.ConcurrencyVersion.ShouldNotBe(deletedVersion);
    }

    /// <summary>Preserves double precision on insert and update of current conditions.</summary>
    /// <example><code>await tests.CurrentWeather_UpsertInsertAndUpdate_PersistsWeatherMeasurements();</code></example>
    [Fact]
    public async Task CurrentWeather_UpsertInsertAndUpdate_PersistsWeatherMeasurements()
    {
        // Arrange
        await using var serviceProvider = await this.CreateServiceProviderAsync();
        var city = await SeedCityAsync(serviceProvider);
        var weather = CurrentWeather.Create(city.Id);
        weather.Temperature = Temperature.FromCelsius(18.5123456789012).ThrowIfFailed().Value;
        weather.ApparentTemperature = Temperature.FromCelsius(17.0).ThrowIfFailed().Value;
        weather.Humidity = Percentage.FromPercent(65.123456m).ThrowIfFailed().Value;
        weather.WeatherCode = 2;
        weather.WindSpeed = 12.5m;
        weather.WindDirection = 220;
        weather.WindGusts = 21.5m;
        weather.Precipitation = 0.3m;
        weather.CloudCover = Percentage.FromPercent(40.75m).ThrowIfFailed().Value;
        weather.Pressure = 1012.4m;
        weather.RetrievedAt = DateTime.UtcNow.AddMinutes(-5);

        // Act - insert through upsert
        var insertResult = await weather.UpsertAsync();
        var foundResult = await CurrentWeather.FindOneAsync(new CurrentWeatherByCitySpecification(city.Id));

        // Assert - inserted state persisted
        insertResult.IsSuccess.ShouldBeTrue(string.Join("; ", insertResult.Errors.Select(e => e.Message)));
        insertResult.Value.action.ShouldBe(RepositoryActionResult.Inserted);
        foundResult.Value.Temperature.Celsius.ShouldBe(18.5123456789012);
        foundResult.Value.Humidity.Value.ShouldBe(65.123456m);
        foundResult.Value.CloudCover.Value.ShouldBe(40.75m);
        foundResult.Value.Pressure.ShouldBe(1012.4m);

        // Act - update existing row
        foundResult.Value.Temperature = Temperature.FromCelsius(22.1234567890123).ThrowIfFailed().Value;
        foundResult.Value.Humidity = Percentage.FromPercent(100).ThrowIfFailed().Value;
        foundResult.Value.CloudCover = Percentage.FromPercent(0).ThrowIfFailed().Value;
        foundResult.Value.WeatherCode = 61;
        foundResult.Value.RetrievedAt = DateTime.UtcNow;
        var updateResult = await foundResult.Value.UpsertAsync();

        // Assert
        updateResult.IsSuccess.ShouldBeTrue(string.Join("; ", updateResult.Errors.Select(e => e.Message)));
        updateResult.Value.action.ShouldBe(RepositoryActionResult.Updated);
        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var persisted = await dbContext.CurrentWeathers.SingleAsync(cw => cw.CityId == city.Id);
        persisted.Temperature.Celsius.ShouldBe(22.1234567890123);
        persisted.Humidity.Value.ShouldBe(100m);
        persisted.CloudCover.Value.ShouldBe(0m);
        persisted.WeatherCode.ShouldBe(61);
    }

    /// <summary>Checks that profile writes preserve the email value object, preferences and audit state.</summary>
    /// <example><code>await tests.UserProfile_InsertFindUpdateAndSoftDelete_PersistsProfilePreferencesAndAuditState();</code></example>
    [Fact]
    public async Task UserProfile_InsertFindUpdateAndSoftDelete_PersistsProfilePreferencesAndAuditState()
    {
        // Arrange
        await using var serviceProvider = await this.CreateServiceProviderAsync();
        var email = EmailAddress.Create("test@EXAMPLE.COM").ThrowIfFailed().Value;
        var profile = UserProfile.Create(TestData.TestUserId, email, "Test User");

        // Act - insert and find by UserId, not entity Id
        var insertResult = await profile.InsertAsync();
        var foundResult = await UserProfile.FindOneAsync(new UserProfileByUserSpecification(TestData.TestUserId));

        // Assert - inserted profile persisted
        insertResult.IsSuccess.ShouldBeTrue(string.Join("; ", insertResult.Errors.Select(e => e.Message)));
        foundResult.Value.Id.ShouldNotBe(UserProfileId.Create(Guid.Parse(TestData.TestUserId)));
        foundResult.Value.Email.ShouldBe(email);
        foundResult.Value.TemperatureUnit.ShouldBe(TemperatureUnit.Celsius);

        // Act - update profile fields, preferences, and audit state
        var updatedEmail = EmailAddress.Create("Updated@BÜCHER.example").ThrowIfFailed().Value;
        foundResult.Value.UpdateProfile("Updated User", updatedEmail);
        foundResult.Value.UpdatePreferences(TemperatureUnit.Fahrenheit, WindSpeedUnit.Mph);
        foundResult.Value.SoftDelete();
        var updateResult = await foundResult.Value.UpdateAsync();

        // Assert
        updateResult.IsSuccess.ShouldBeTrue(string.Join("; ", updateResult.Errors.Select(e => e.Message)));
        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var persisted = await dbContext.UserProfiles.SingleAsync(p => p.UserId == TestData.TestUserId);
        persisted.Name.ShouldBe("Updated User");
        persisted.Email.ShouldBe(updatedEmail);
        persisted.Email.Value.ShouldBe("Updated@xn--bcher-kva.example");
        persisted.TemperatureUnit.ShouldBe(TemperatureUnit.Fahrenheit);
        persisted.WindSpeedUnit.ShouldBe(WindSpeedUnit.Mph);
        persisted.AuditState.IsDeleted().ShouldBeTrue();
    }

    [Fact]
    public async Task UserSubscription_InsertFindUpdateCancelAndReactivate_PersistsPlanStatusAndAuditState()
    {
        // Arrange
        await using var serviceProvider = await this.CreateServiceProviderAsync();
        var subscription = UserSubscription.CreateFree(TestData.TestUserId);

        // Act - insert and find by user id
        var insertResult = await subscription.InsertAsync();
        var foundResult = await UserSubscription.FindOneAsync(new SubscriptionByUserSpecification(TestData.TestUserId));

        // Assert - inserted free subscription persisted
        insertResult.IsSuccess.ShouldBeTrue(string.Join("; ", insertResult.Errors.Select(e => e.Message)));
        foundResult.Value.Plan.ShouldBe(SubscriptionPlan.Free);
        foundResult.Value.Status.ShouldBe(SubscriptionStatus.Active);
        foundResult.Value.BillingCycle.ShouldBe(SubscriptionBillingCycle.Never);

        // Act - update plan and cancel
        foundResult.Value.ChangePlan(SubscriptionPlan.Basic, SubscriptionBillingCycle.Monthly);
        foundResult.Value.Cancel();
        var cancelResult = await foundResult.Value.UpdateAsync();

        // Assert - cancelled state persisted
        cancelResult.IsSuccess.ShouldBeTrue(string.Join("; ", cancelResult.Errors.Select(e => e.Message)));
        using (var scope = serviceProvider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
            var persisted = await dbContext.UserSubscriptions.SingleAsync(s => s.UserId == TestData.TestUserId);
            persisted.Plan.ShouldBe(SubscriptionPlan.Basic);
            persisted.Status.ShouldBe(SubscriptionStatus.Cancelled);
            persisted.BillingCycle.ShouldBe(SubscriptionBillingCycle.Monthly);
            persisted.EndDate.ShouldNotBeNull();
        }

        // Act - soft-delete then reactivate
        foundResult.Value.AuditState.SetDeleted("test", "subscription test");
        foundResult.Value.Reactivate();
        var reactivateResult = await foundResult.Value.UpdateAsync();

        // Assert
        reactivateResult.IsSuccess.ShouldBeTrue(string.Join("; ", reactivateResult.Errors.Select(e => e.Message)));
        var reactivated = await UserSubscription.FindOneAsync(new SubscriptionByUserSpecification(TestData.TestUserId));
        reactivated.Value.Status.ShouldBe(SubscriptionStatus.Active);
        reactivated.Value.EndDate.ShouldBeNull();
        reactivated.Value.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Restores the daily and hourly temperatures from SQL Server.</summary>
    /// <example><code>await tests.UpsertAsync_NewForecast_InsertsWithHourlyForecasts();</code></example>
    [Fact]
    public async Task UpsertAsync_NewForecast_InsertsWithHourlyForecasts()
    {
        // Arrange
        await using var serviceProvider = await this.CreateServiceProviderAsync();
        var city = await SeedCityAsync(serviceProvider);
        var forecastDate = DateOnly.FromDateTime(DateTime.UtcNow.Date.AddDays(1));
        var forecast = WeatherForecast.Create(city.Id);
        forecast.ForecastDate = forecastDate;
        forecast.TemperatureMax = Temperature.FromCelsius(24).ThrowIfFailed().Value;
        forecast.TemperatureMin = Temperature.FromCelsius(14).ThrowIfFailed().Value;
        forecast.ApparentTemperatureMax = Temperature.FromCelsius(23.125).ThrowIfFailed().Value;
        forecast.ApparentTemperatureMin = Temperature.FromCelsius(-0.125).ThrowIfFailed().Value;
        forecast.DayWeatherCode = 3;
        forecast.RetrievedAt = DateTime.UtcNow;
        forecast.HourlyForecasts = Enumerable.Range(0, 24)
            .Select(h => new HourlyForecast
            {
                Hour = h,
                Temperature = Temperature.FromCelsius(10 + h).ThrowIfFailed().Value,
                ApparentTemperature = Temperature.FromCelsius(-0.123456789 + h).ThrowIfFailed().Value,
                RelativeHumidity = Percentage.FromPercent(50.125m + h).ThrowIfFailed().Value,
                CloudCover = Percentage.FromPercent(20.75m + h).ThrowIfFailed().Value,
                WeatherCode = 3
            })
            .ToList();

        // Act
        var upsertResult = await forecast.UpsertAsync();

        // Assert - upsert succeeded
        upsertResult.IsSuccess.ShouldBeTrue(string.Join("; ", upsertResult.Errors.Select(e => e.Message)));
        upsertResult.Value.action.ShouldBe(RepositoryActionResult.Inserted);

        // Act - find by specification
        var spec = new WeatherForecastByCityAndDateSpecification(city.Id, forecastDate);
        var foundResult = await WeatherForecast.FindOneAsync(
            spec,
            new FindOptions<WeatherForecast>().AddInclude(new IncludeOption<WeatherForecast>(f => f.HourlyForecasts)));

        // Assert - found entity matches
        foundResult.IsSuccess.ShouldBeTrue(string.Join("; ", foundResult.Errors.Select(e => e.Message)));
        foundResult.Value.ShouldNotBeNull();
        foundResult.Value.TemperatureMax.Celsius.ShouldBe(24);
        foundResult.Value.ApparentTemperatureMax.Celsius.ShouldBe(23.125);
        foundResult.Value.ApparentTemperatureMin.Celsius.ShouldBe(-0.125);
        var firstHour = foundResult.Value.HourlyForecasts.Single(h => h.Hour == 0);
        firstHour.ApparentTemperature.Celsius.ShouldBe(-0.123456789);
        firstHour.RelativeHumidity.Value.ShouldBe(50.125m);
        firstHour.CloudCover.Value.ShouldBe(20.75m);
        foundResult.Value.DayWeatherCode.ShouldBe(3);
        foundResult.Value.HourlyForecasts.Count.ShouldBe(24);
    }

    /// <summary>Replaces hourly readings and persists the new daily range.</summary>
    /// <example><code>await tests.UpsertAsync_ExistingForecast_ReplacesHourlyForecastsAndUpdatesScalars();</code></example>
    [Fact]
    public async Task UpsertAsync_ExistingForecast_ReplacesHourlyForecastsAndUpdatesScalars()
    {
        // Arrange
        await using var serviceProvider = await this.CreateServiceProviderAsync();
        var city = await SeedCityAsync(serviceProvider, "Berlin", "DE", "Europe/Berlin", 2950159, 34m);
        var forecastDate = DateOnly.FromDateTime(DateTime.UtcNow.Date.AddDays(1));
        var forecast = WeatherForecast.Create(city.Id);
        forecast.ForecastDate = forecastDate;
        forecast.TemperatureMax = Temperature.FromCelsius(20).ThrowIfFailed().Value;
        forecast.TemperatureMin = Temperature.FromCelsius(10).ThrowIfFailed().Value;
        forecast.ApparentTemperatureMax = Temperature.FromCelsius(23.125).ThrowIfFailed().Value;
        forecast.ApparentTemperatureMin = Temperature.FromCelsius(-0.125).ThrowIfFailed().Value;
        forecast.DayWeatherCode = 1;
        forecast.RetrievedAt = DateTime.UtcNow;
        forecast.HourlyForecasts = Enumerable.Range(0, 24)
            .Select(h => new HourlyForecast
            {
                Hour = h,
                Temperature = Temperature.FromCelsius(8 + h).ThrowIfFailed().Value,
                ApparentTemperature = Temperature.FromCelsius(-0.123456789 + h).ThrowIfFailed().Value,
                RelativeHumidity = Percentage.FromPercent(50.125m + h).ThrowIfFailed().Value,
                CloudCover = Percentage.FromPercent(20.75m + h).ThrowIfFailed().Value,
                WeatherCode = 1
            })
            .ToList();

        var insertResult = await forecast.UpsertAsync();
        insertResult.IsSuccess.ShouldBeTrue(string.Join("; ", insertResult.Errors.Select(e => e.Message)));

        // Act - mutate scalars and replace children
        var spec = new WeatherForecastByCityAndDateSpecification(city.Id, forecastDate);
        var found = (await WeatherForecast.FindOneAsync(spec)).Value;

        found.TemperatureMax = Temperature.FromCelsius(29).ThrowIfFailed().Value;
        found.TemperatureMin = Temperature.FromCelsius(18).ThrowIfFailed().Value;
        found.DayWeatherCode = 61;
        found.HourlyForecasts.Clear();
        for (var h = 0; h < 24; h++)
        {
            found.HourlyForecasts.Add(new HourlyForecast
            {
                Hour = h,
                Temperature = Temperature.FromCelsius(20 + h).ThrowIfFailed().Value,
                ApparentTemperature = Temperature.FromCelsius(-0.123456789 + h).ThrowIfFailed().Value,
                RelativeHumidity = Percentage.FromPercent(50.125m + h).ThrowIfFailed().Value,
                CloudCover = Percentage.FromPercent(20.75m + h).ThrowIfFailed().Value,
                WeatherCode = 61
            });
        }

        var updateResult = await found.UpsertAsync();

        // Assert - upsert result
        updateResult.IsSuccess.ShouldBeTrue(string.Join("; ", updateResult.Errors.Select(e => e.Message)));
        updateResult.Value.action.ShouldBe(RepositoryActionResult.Updated);

        // Assert - persisted state via DbContext Include
        using var assertScope = serviceProvider.CreateScope();
        var assertDb = assertScope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var persisted = await assertDb.WeatherForecasts
            .Include(f => f.HourlyForecasts)
            .SingleAsync(f => f.CityId == city.Id && f.ForecastDate == forecastDate);

        persisted.TemperatureMax.Celsius.ShouldBe(29);
        persisted.TemperatureMin.Celsius.ShouldBe(18);
        persisted.DayWeatherCode.ShouldBe(61);
        persisted.HourlyForecasts.Count.ShouldBe(24);
        persisted.HourlyForecasts.ShouldAllBe(hf => hf.WeatherCode == 61);
        persisted.HourlyForecasts.OrderBy(h => h.Hour).First().Temperature.Celsius.ShouldBe(20);
        persisted.HourlyForecasts.OrderBy(h => h.Hour).Last().Temperature.Celsius.ShouldBe(43);
    }

    private async Task<ServiceProvider> CreateServiceProviderAsync()
    {
        var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"WeatherFiesta_{Guid.NewGuid():N}"
        }.ConnectionString;

        var services = new ServiceCollection();
        services.AddLogging();
        WeatherFiestaApplicationTestHost.RegisterModules(services, connectionString);

        var serviceProvider = services.BuildServiceProvider();
        ActiveEntityConfigurator.SetGlobalServiceProvider(serviceProvider);

        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        await dbContext.Database.EnsureDeletedAsync();
        await dbContext.Database.EnsureCreatedAsync();
        await scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>().InitializeSchemaAsync();

        return serviceProvider;
    }

    private static City CreateCity(
        string name,
        string countryCode,
        string timeZone,
        long externalId,
        decimal elevation)
    {
        return City.Create(
            name,
            CountryCode.Create(countryCode).ThrowIfFailed().Value,
            timeZone,
            GeoCoordinate.Create(51.5074, -0.1278).Value,
            externalId,
            elevation);
    }

    private static async Task<City> SeedCityAsync(
        IServiceProvider serviceProvider,
        string name = "London",
        string countryCode = "GB",
        string timeZone = "Europe/London",
        long externalId = 2643743,
        decimal elevation = 11m)
    {
        var entity = CreateCity(name, countryCode, timeZone, externalId, elevation);
        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        dbContext.Cities.Add(entity);
        await dbContext.SaveChangesAsync();

        return entity;
    }
}
