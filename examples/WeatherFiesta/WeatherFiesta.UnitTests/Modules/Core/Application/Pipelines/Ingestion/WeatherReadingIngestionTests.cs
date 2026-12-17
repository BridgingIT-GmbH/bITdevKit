// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.UnitTests.Modules.Core.Ingestion;

using BridgingIT.DevKit.Domain.Model;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Checks that invalid weather readings fail before the pipeline tries to save them.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~WeatherReadingIngestionTests</code></example>
public sealed class WeatherReadingIngestionTests
{
    /// <summary>Rejects an invalid current or apparent temperature from the weather provider.</summary>
    /// <example><code>await tests.CurrentWeather_InvalidReading_ReturnsFailure(12, double.NaN);</code></example>
    [Theory]
    [InlineData(-274, 12)]
    [InlineData(12, double.NaN)]
    public async Task CurrentWeather_InvalidReading_ReturnsFailure(double actual, double apparent)
    {
        IPipelineStep sut = new PersistCurrentWeatherStep(NullLogger<PersistCurrentWeatherStep>.Instance);
        var context = CreateContext(new WeatherIngestionResult
        {
            CurrentWeather = new CurrentWeatherData
            {
                TemperatureCelsius = actual,
                ApparentTemperatureCelsius = apparent
            }
        });

        var control = await sut.ExecuteAsync(context, Result.Success(), new PipelineExecutionOptions(), CancellationToken.None);

        control.Result.IsFailure.ShouldBeTrue();
        control.Result.Messages.ShouldContain(message => message.Contains("absolute zero"));
    }

    /// <summary>Rejects an invalid daily or hourly reading before replacing the forecast.</summary>
    /// <example><code>await tests.Forecast_InvalidReading_ReturnsFailure(8, -300);</code></example>
    [Theory]
    [InlineData(double.PositiveInfinity, 8)]
    [InlineData(8, -300)]
    public async Task Forecast_InvalidReading_ReturnsFailure(double daily, double hourly)
    {
        IPipelineStep sut = new PersistWeatherForecastsStep(NullLogger<PersistWeatherForecastsStep>.Instance);
        var forecast = new ForecastData
        {
            ApparentTemperatureMinCelsius = daily,
            HourlyForecasts = [new HourlyForecastData { TemperatureCelsius = hourly }]
        };
        var context = CreateContext(new WeatherIngestionResult { Forecasts = [forecast] });

        var control = await sut.ExecuteAsync(context, Result.Success(), new PipelineExecutionOptions(), CancellationToken.None);

        control.Result.IsFailure.ShouldBeTrue();
        control.Result.Messages.ShouldContain(message => message.Contains("absolute zero"));
    }

    /// <summary>Rejects percentages outside the weather range before attempting to save current or hourly readings.</summary>
    /// <example><code>await tests.InvalidPercentages_RejectCurrentAndHourlyReadings(50, 100.25);</code></example>
    [Theory]
    [InlineData(-0.1, 25)]
    [InlineData(101, 25)]
    [InlineData(50, -1)]
    [InlineData(50, 100.25)]
    [InlineData(double.NaN, 25)]
    [InlineData(50, double.PositiveInfinity)]
    public async Task InvalidPercentages_RejectCurrentAndHourlyReadings(double humidity, double cloudCover)
    {
        // Arrange
        IPipelineStep current = new PersistCurrentWeatherStep(NullLogger<PersistCurrentWeatherStep>.Instance);
        IPipelineStep hourly = new PersistWeatherForecastsStep(NullLogger<PersistWeatherForecastsStep>.Instance);
        var hour = new HourlyForecastData { RelativeHumidity = humidity, CloudCoverPercent = cloudCover };
        var context = CreateContext(new WeatherIngestionResult
        {
            CurrentWeather = new CurrentWeatherData { RelativeHumidity = humidity, CloudCoverPercent = cloudCover },
            Forecasts = [new ForecastData { HourlyForecasts = [hour] }]
        });

        // Act
        var currentResult = await current.ExecuteAsync(context, Result.Success(), new PipelineExecutionOptions(), CancellationToken.None);
        var hourlyResult = await hourly.ExecuteAsync(context, Result.Success(), new PipelineExecutionOptions(), CancellationToken.None);

        // Assert
        currentResult.Result.IsFailure.ShouldBeTrue();
        hourlyResult.Result.IsFailure.ShouldBeTrue();
        currentResult.Result.Messages.ShouldContain(message => message.Contains("between 0 and 100 percent"));
        hourlyResult.Result.Messages.ShouldContain(message => message.Contains("between 0 and 100 percent"));
    }

    private static WeatherIngestionContext CreateContext(WeatherIngestionResult data)
    {
        var country = CountryCode.Create("DE").ThrowIfFailed().Value;
        var location = GeoCoordinate.Create(52.52, 13.405).ThrowIfFailed().Value;
        var city = City.Create("Berlin", country, "Europe/Berlin", location);
        return new WeatherIngestionContext(city) { Data = data };
    }
}
