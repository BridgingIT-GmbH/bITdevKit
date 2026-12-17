// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;
using Microsoft.Extensions.Logging;

/// <summary>
/// Persists forecast weather fetched by the weather ingestion pipeline.
/// </summary>
/// <example><code>var step = new PersistWeatherForecastsStep(logger);</code></example>
public sealed class PersistWeatherForecastsStep(ILogger<PersistWeatherForecastsStep> logger) : AsyncPipelineStep<WeatherIngestionContext>
{
    /// <inheritdoc />
    protected override async ValueTask<PipelineControl> ExecuteAsync(
        WeatherIngestionContext context,
        Result result,
        PipelineExecutionOptions options,
        CancellationToken cancellationToken)
    {
        var city = context.City;
        var forecasts = context.Data?.Forecasts;
        if (forecasts is null)
        {
            logger.LogWarning("weather persistence failed for city {CityId} ({CityName}): forecasts are missing", city.Id, city.Name);
            return PipelineControl.Terminate(Result.Failure().WithError("Forecasts are missing."));
        }

        foreach (var forecastData in forecasts)
        {
            var upsertResult = await this.UpsertForecastAsync(city, forecastData, cancellationToken);
            if (upsertResult.IsFailure)
            {
                return PipelineControl.Terminate(upsertResult);
            }
        }

        return PipelineControl.Continue(result.WithMessage($"Weather forecasts persisted for city {city.Id}."));
    }

    private async Task<Result> UpsertForecastAsync(
        City city,
        ForecastData forecastData,
        CancellationToken cancellationToken)
    {
        var maximum = Temperature.FromCelsius(forecastData.TemperatureMaxCelsius);
        var minimum = Temperature.FromCelsius(forecastData.TemperatureMinCelsius);
        var apparentMax = Temperature.FromCelsius(forecastData.ApparentTemperatureMaxCelsius);
        var apparentMin = Temperature.FromCelsius(forecastData.ApparentTemperatureMinCelsius);
        if (maximum.IsFailure || minimum.IsFailure || apparentMax.IsFailure || apparentMin.IsFailure)
        {
            return Result.Merge(maximum, minimum, apparentMax, apparentMin);
        }

        var hours = new List<HourlyForecast>();
        foreach (var hourlyForecast in forecastData.HourlyForecasts ?? [])
        {
            if (hourlyForecast.RelativeHumidity is not (>= 0 and <= 100) ||
                hourlyForecast.CloudCoverPercent is not (>= 0 and <= 100))
            {
                return Result.Failure("Hourly humidity and cloud cover must be between 0 and 100 percent.");
            }

            var temperature = Temperature.FromCelsius(hourlyForecast.TemperatureCelsius);
            var apparent = Temperature.FromCelsius(hourlyForecast.ApparentTemperatureCelsius);
            if (temperature.IsFailure || apparent.IsFailure)
            {
                return Result.Merge(temperature, apparent);
            }

            hours.Add(new HourlyForecast
            {
                Hour = hourlyForecast.Hour.Hour,
                Temperature = temperature.Value,
                ApparentTemperature = apparent.Value,
                WeatherCode = hourlyForecast.WeatherCode,
                PrecipitationProbability = (int)hourlyForecast.PrecipitationProbability,
                Precipitation = (decimal)hourlyForecast.PrecipitationMm,
                WindSpeed = (decimal)hourlyForecast.WindSpeedKmh,
                WindDirection = hourlyForecast.WindDirectionDegrees,
                WindGusts = (decimal)hourlyForecast.WindGustsKmh,
                RelativeHumidity = Percentage.FromPercent((decimal)hourlyForecast.RelativeHumidity).Value,
                CloudCover = Percentage.FromPercent((decimal)hourlyForecast.CloudCoverPercent).Value,
                Visibility = (decimal)hourlyForecast.VisibilityMeters,
                IsDay = hourlyForecast.IsDay
            });
        }

        var forecastDate = DateOnly.FromDateTime(forecastData.ForecastDate);
        var existingForecast = await WeatherForecast.FindOneAsync(new WeatherForecastByCityAndDateSpecification(city.Id, forecastDate), null, cancellationToken);
        WeatherForecast forecast = null;
        if (existingForecast.IsSuccess)
        {
            forecast = existingForecast.Value;
        }
        else if (existingForecast.Errors.Any(e => e is NotFoundError))
        {
            forecast = WeatherForecast.Create(city.Id);
        }
        else
        {
            logger.LogWarning("Failed to find existing forecast for city {CityId} ({CityName}) date {ForecastDate}: {Errors}",
                city.Id, city.Name, forecastData.ForecastDate,
                string.Join("; ", existingForecast.Errors.Select(e => e.Message)));
            return Result.Failure(existingForecast.Messages, existingForecast.Errors);
        }

        forecast.ForecastDate = forecastDate;
        forecast.DayWeatherCode = forecastData.WeatherCode;
        forecast.TemperatureMax = maximum.Value;
        forecast.TemperatureMin = minimum.Value;
        forecast.ApparentTemperatureMax = apparentMax.Value;
        forecast.ApparentTemperatureMin = apparentMin.Value;
        forecast.PrecipitationSum = (decimal)forecastData.PrecipitationSumMm;
        forecast.PrecipitationProbabilityMax = (int)forecastData.PrecipitationProbability;
        forecast.WindSpeedMax = (decimal)forecastData.WindSpeedMaxKmh;
        forecast.WindGustsMax = (decimal)forecastData.WindGustsMaxKmh;
        forecast.DominantWindDirection = forecastData.DominantWindDirectionDegrees;
        forecast.UvIndexMax = (decimal)(forecastData.UvIndex ?? 0);
        forecast.SunshineDurationSeconds = forecastData.SunshineDurationSeconds;
        forecast.DaylightDurationSeconds = forecastData.DaylightDurationSeconds;
        forecast.Sunrise = forecastData.Sunrise ?? DateTime.MinValue;
        forecast.Sunset = forecastData.Sunset ?? DateTime.MinValue;
        forecast.RetrievedAt = DateTime.UtcNow;
        forecast.HourlyForecasts = hours;

        var forecastUpsertResult = await forecast.UpsertAsync(cancellationToken);
        if (forecastUpsertResult.IsSuccess)
        {
            return Result.Success();
        }

        logger.LogWarning("Failed to upsert forecast for city {CityId} ({CityName}) date {ForecastDate}: {Errors}",
            city.Id, city.Name, forecastData.ForecastDate,
            string.Join("; ", forecastUpsertResult.Errors.Select(e => e.Message)));
        return Result.Failure(forecastUpsertResult.Messages, forecastUpsertResult.Errors);
    }
}