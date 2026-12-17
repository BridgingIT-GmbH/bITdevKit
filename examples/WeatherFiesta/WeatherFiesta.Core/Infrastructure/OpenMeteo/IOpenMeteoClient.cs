// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.OpenMeteo;

using BridgingIT.DevKit.Common;

/// <summary>
/// Client abstraction for Open-Meteo weather and geocoding APIs.
/// </summary>
/// <example><code>var forecast = await client.GetWeatherAsync(52.52, 13.405, "Europe/Berlin", 3);</code></example>
public interface IOpenMeteoClient
{
    /// <summary>
    /// Checks whether the Open-Meteo geocoding and forecast APIs can be reached.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result describing the connectivity check outcome.</returns>
    /// <example>
    /// <code>
    /// var result = await client.CheckHealthAsync(cancellationToken);
    /// </code>
    /// </example>
    Task<Result> CheckHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches for cities by name using the Open-Meteo Geocoding API.
    /// Returns the first match only.
    /// </summary>
    Task<GeocodingResult> SearchCitiesAsync(string name, string countryCode = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches for cities by name using the Open-Meteo Geocoding API.
    /// Returns all matching results.
    /// </summary>
    Task<GeocodingResponse> SearchCitiesAllAsync(string name, string countryCode = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a specific city by its Open-Meteo external ID.
    /// </summary>
    Task<GeocodingResult> LookupCityAsync(long externalId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches current weather and forecast data for a given location.
    /// </summary>
    /// <example><code>var forecast = await client.GetWeatherAsync(52.52, 13.405, "Europe/Berlin", 3);</code></example>
    Task<WeatherData> GetWeatherAsync(double latitude, double longitude, string timeZone, int forecastDays, CancellationToken cancellationToken = default);
}
