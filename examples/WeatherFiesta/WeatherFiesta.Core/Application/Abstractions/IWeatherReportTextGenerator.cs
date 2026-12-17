// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

/// <summary>
/// Generates weather report text from compact structured weather input.
/// </summary>
public interface IWeatherReportTextGenerator
{
    /// <summary>Generates a weather report summary.</summary>
    Task<Result<string>> GenerateAsync(
        WeatherReportTextGenerationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Compact structured input for weather report text generation.
/// </summary>
public sealed record WeatherReportTextGenerationRequest(
    string CityName,
    WeatherReportType ReportType,
    DateTime PeriodStartUtc,
    DateTime PeriodEndUtc,
    DateOnly ForecastDateStart,
    DateOnly ForecastDateEndExclusive,
    IReadOnlyCollection<WeatherForecastDayInput> Days,
    CurrentWeatherInput CurrentWeather);

/// <summary>
/// Current weather input for report generation.
/// </summary>
/// <example><code>var celsius = input.Temperature;</code></example>
public sealed record CurrentWeatherInput(
    double Temperature,
    double ApparentTemperature,
    decimal Humidity,
    int WeatherCode,
    decimal WindSpeed,
    int WindDirection,
    decimal WindGusts,
    decimal Precipitation,
    decimal CloudCover,
    decimal Pressure,
    DateTime RetrievedAt);

/// <summary>
/// Daily forecast input for report generation.
/// </summary>
/// <example><code>var celsius = input.TemperatureMax;</code></example>
public sealed record WeatherForecastDayInput(
    DateOnly ForecastDate,
    int WeatherCode,
    double TemperatureMin,
    double TemperatureMax,
    double ApparentTemperatureMin,
    double ApparentTemperatureMax,
    decimal PrecipitationSum,
    int PrecipitationProbabilityMax,
    decimal WindSpeedMax,
    decimal WindGustsMax,
    int DominantWindDirection,
    decimal UvIndexMax,
    int SunshineDurationSeconds,
    int DaylightDurationSeconds,
    IReadOnlyCollection<WeatherForecastHourHighlightInput> HourHighlights);

/// <summary>
/// Selected hourly forecast highlight input for report generation.
/// </summary>
/// <example><code>var celsius = input.Temperature;</code></example>
public sealed record WeatherForecastHourHighlightInput(
    int Hour,
    double Temperature,
    double ApparentTemperature,
    int PrecipitationProbability,
    decimal Precipitation,
    int WeatherCode,
    decimal WindSpeed,
    decimal WindGusts,
    decimal CloudCover,
    bool IsDay);
