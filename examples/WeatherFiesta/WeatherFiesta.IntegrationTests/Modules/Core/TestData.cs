// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;

/// <summary>
/// Static test data and seeding logic for WeatherFiesta integration tests.
/// All entities have deterministic IDs for reliable assertions.
/// </summary>
/// <example><code>await TestData.SeedAsync(core, subscriptions);</code></example>
public static class TestData
{
    // ──────────────────────────────────────────────────────────────────────────────
    // User IDs
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Standard test user ID (matches TestAuthenticationHandler).</summary>
    public const string TestUserId = "00000000-0000-0000-0000-000000000001";

    /// <summary>Admin test user ID for admin-scoped tests.</summary>
    public const string AdminUserId = "00000000-0000-0000-0000-000000000002";

    // ──────────────────────────────────────────────────────────────────────────────
    // City IDs
    // ──────────────────────────────────────────────────────────────────────────────

    public static readonly Guid LondonCityGuid = Guid.Parse("00000000-0000-0000-0000-000000000010");
    public static readonly Guid ParisCityGuid = Guid.Parse("00000000-0000-0000-0000-000000000020");
    public static readonly Guid BerlinCityGuid = Guid.Parse("00000000-0000-0000-0000-000000000030");

    /// <summary>London city entity (seeded).</summary>
    /// <example><code>var city = TestData.CreateLondon();</code></example>
    public static City CreateLondon() => City.Create(
        "London", CountryCode.Create("GB").ThrowIfFailed().Value, "Europe/London",
        GeoCoordinate.Create(51.5074, -0.1278).Value, 2643743, 11m);

    /// <summary>Paris city entity (seeded).</summary>
    /// <example><code>var city = TestData.CreateParis();</code></example>
    public static City CreateParis() => City.Create(
        "Paris", CountryCode.Create("FR").ThrowIfFailed().Value, "Europe/Paris",
        GeoCoordinate.Create(48.8566, 2.3522).Value, 2988507, 35m);

    /// <summary>Berlin city entity (not seeded — for create tests).</summary>
    /// <example><code>var city = TestData.CreateBerlin();</code></example>
    public static City CreateBerlin() => City.Create(
        "Berlin", CountryCode.Create("DE").ThrowIfFailed().Value, "Europe/Berlin",
        GeoCoordinate.Create(52.52, 13.405).Value, 2950159, 34m);

    // ──────────────────────────────────────────────────────────────────────────────
    // UserCity IDs
    // ──────────────────────────────────────────────────────────────────────────────

    public static readonly Guid LondonSubscriptionGuid = Guid.Parse("00000000-0000-0000-0000-100000000001");

    // ──────────────────────────────────────────────────────────────────────────────
    // Seeding
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Seeds the InMemory database with deterministic test data.
    /// Idempotent — uses try/catch to handle duplicate key scenarios with InMemory.
    /// </summary>
    /// <example><code>await TestData.SeedAsync(dbContext, subscriptions);</code></example>
    public static async Task SeedAsync(CoreDbContext dbContext, SubscriptionsDbContext subscriptions)
    {
        // Check using direct DB query — InMemory store is shared across scopes
        if (dbContext.Cities.IgnoreAutoIncludes().Any(c => c.Id == CityId.Create(LondonCityGuid)))
        {
            return; // Already seeded
        }

        // Cities
        var london = CreateLondon();
        london.Id = CityId.Create(LondonCityGuid);
        dbContext.Cities.Add(london);

        var paris = CreateParis();
        paris.Id = CityId.Create(ParisCityGuid);
        dbContext.Cities.Add(paris);

        // User city subscriptions (test user → London as primary)
        var londonSubscription = UserCity.Create(TestUserId, london.Id, isPrimary: true, displayOrder: 0);
        londonSubscription.Id = UserCityId.Create(LondonSubscriptionGuid);
        dbContext.UserCities.Add(londonSubscription);

        // Current weather for recommendation and dashboard scenarios.
        var londonWeather = CurrentWeather.Create(london.Id);
        londonWeather.Temperature = Temperature.FromCelsius(16).ThrowIfFailed().Value;
        londonWeather.ApparentTemperature = Temperature.FromCelsius(14).ThrowIfFailed().Value;
        londonWeather.Humidity = Percentage.FromPercent(82.25m).ThrowIfFailed().Value;
        londonWeather.WeatherCode = 51;
        londonWeather.WindSpeed = 18m;
        londonWeather.WindDirection = 225;
        londonWeather.WindGusts = 32m;
        londonWeather.Precipitation = 1.2m;
        londonWeather.CloudCover = Percentage.FromPercent(90.5m).ThrowIfFailed().Value;
        londonWeather.Pressure = 1008m;
        londonWeather.RetrievedAt = DateTime.UtcNow;
        dbContext.CurrentWeathers.Add(londonWeather);

        var londonForecast = WeatherForecast.Create(london.Id);
        londonForecast.ForecastDate = DateOnly.FromDateTime(DateTime.UtcNow);
        londonForecast.DayWeatherCode = 51;
        londonForecast.TemperatureMax = Temperature.FromCelsius(17).ThrowIfFailed().Value;
        londonForecast.TemperatureMin = Temperature.FromCelsius(11).ThrowIfFailed().Value;
        londonForecast.ApparentTemperatureMax = Temperature.FromCelsius(15).ThrowIfFailed().Value;
        londonForecast.ApparentTemperatureMin = Temperature.FromCelsius(9).ThrowIfFailed().Value;
        londonForecast.PrecipitationSum = 2.4m;
        londonForecast.PrecipitationProbabilityMax = 70;
        londonForecast.WindSpeedMax = 22m;
        londonForecast.WindGustsMax = 38m;
        londonForecast.DominantWindDirection = 225;
        londonForecast.UvIndexMax = 3m;
        londonForecast.SunshineDurationSeconds = 16200;
        londonForecast.DaylightDurationSeconds = 54600;
        londonForecast.Sunrise = DateTime.UtcNow.Date.AddHours(4).AddMinutes(50);
        londonForecast.Sunset = DateTime.UtcNow.Date.AddHours(21).AddMinutes(20);
        londonForecast.RetrievedAt = DateTime.UtcNow;
        dbContext.WeatherForecasts.Add(londonForecast);

        var nextBusinessDay = new BusinessCalendar().NextBusinessDay(DateOnly.FromDateTime(DateTime.UtcNow));
        var nextBusinessDayReportPeriod = CreateReportPeriod(nextBusinessDay, nextBusinessDay.AddDays(1), london.TimeZone);
        var nextBusinessDayReport = WeatherReport.Create(
            london.Id,
            WeatherReportType.NextBusinessDay,
            nextBusinessDayReportPeriod.PeriodStartUtc,
            nextBusinessDayReportPeriod.PeriodEndUtc,
            nextBusinessDayReportPeriod.ForecastDateStart,
            nextBusinessDayReportPeriod.ForecastDateEndExclusive);
        nextBusinessDayReport.SetContent("Next business day in London is expected to be cool with a chance of rain.");
        dbContext.WeatherReports.Add(nextBusinessDayReport);

        // User profile
        var email = EmailAddress.Create("test@example.com").ThrowIfFailed().Value;
        var profile = UserProfile.Create(TestUserId, email, "Test User");
        dbContext.UserProfiles.Add(profile);

        // User subscription (Free plan)
        var subscription = UserSubscription.CreateFree(TestUserId);
        await subscriptions.InitializeSchemaAsync();
        subscriptions.UserSubscriptions.Add(subscription);
        await subscriptions.SaveChangesAsync();

        await dbContext.SaveChangesAsync();
    }

    private static WeatherReportPeriod CreateReportPeriod(DateOnly localStart, DateOnly localEndExclusive, string timeZoneId)
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var localStartDateTime = localStart.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var localEndDateTime = localEndExclusive.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        return new WeatherReportPeriod(
            TimeZoneInfo.ConvertTimeToUtc(localStartDateTime, timeZone),
            TimeZoneInfo.ConvertTimeToUtc(localEndDateTime, timeZone),
            localStart,
            localEndExclusive,
            timeZoneId);
    }
}
