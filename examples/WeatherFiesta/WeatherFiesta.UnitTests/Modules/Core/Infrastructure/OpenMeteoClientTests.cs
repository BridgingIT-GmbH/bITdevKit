// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.UnitTests.Modules.Core.Infrastructure;

using BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.OpenMeteo;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Checks coordinates and weather readings against a simulated Open-Meteo API.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~OpenMeteoClientTests</code></example>
public sealed class OpenMeteoClientTests
{
    /// <summary>Reads provider temperatures, humidity and cloud cover without losing fractional values.</summary>
    /// <example><code>await tests.GetWeatherAsync_CurrentAndHourlyReadings_PreservesDoublePrecision();</code></example>
    [Fact]
    public async Task GetWeatherAsync_CurrentAndHourlyReadings_PreservesDoublePrecision()
    {
        const string Payload = """
            {
              "current": {
                "temperature_2m": -1.2345678901234567, "apparent_temperature": -3.123456789012345,
                "relative_humidity_2m": 75.125, "cloud_cover": 42.75
              },
              "hourly": {
                "time": ["2026-03-04T12:00"], "temperature_2m": [12.5], "apparent_temperature": [12],
                "relative_humidity_2m": [77.875], "cloud_cover": [2.25],
                "precipitation_probability": [0], "precipitation": [0], "weather_code": [1],
                "wind_speed_10m": [10], "wind_direction_10m": [180], "wind_gusts_10m": [12],
                "visibility": [10000], "is_day": [1]
              }
            }
            """;
        using var client = new HttpClient(new TestHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(Payload) })));
        var sut = new OpenMeteoClient(client, Options.Create(new OpenMeteoClientOptions()), NullLogger<OpenMeteoClient>.Instance);

        var weather = await sut.GetWeatherAsync(51.5, -0.12, "Europe/London", 1);

        weather.Current.Temperature.ShouldBe(-1.2345678901234567);
        weather.Current.ApparentTemperature.ShouldBe(-3.123456789012345);
        weather.Current.Humidity.ShouldBe(75.125);
        weather.Current.CloudCover.ShouldBe(42.75);
        var hour = weather.Hourly.ShouldHaveSingleItem();
        hour.RelativeHumidity.ShouldBe(77.875);
        hour.CloudCover.ShouldBe(2.25);
    }

    /// <summary>Checks that forecast requests preserve more than seven decimal places.</summary>
    /// <example><code>await tests.GetWeatherAsync_PreciseCoordinates_SendsBothValuesWithoutRounding();</code></example>
    [Fact]
    public async Task GetWeatherAsync_PreciseCoordinates_SendsBothValuesWithoutRounding()
    {
        string query = null;
        using var client = new HttpClient(new TestHttpMessageHandler(request =>
        {
            query = request.RequestUri.Query;
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("{}") });
        }));
        var sut = new OpenMeteoClient(client, Options.Create(new OpenMeteoClientOptions()), NullLogger<OpenMeteoClient>.Instance);

        await sut.GetWeatherAsync(51.5074123456789, -0.1278123456789, "Europe/London", 1);

        query.ShouldContain("latitude=51.5074123456789");
        query.ShouldContain("longitude=-0.1278123456789");
    }
}
