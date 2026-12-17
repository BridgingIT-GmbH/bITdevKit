// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core.Models;

/// <summary>
/// DTO representing a city suggestion from geocoding search results.
/// </summary>
/// <example><code>var model = new CitySuggestionModel { Latitude = 52.52, Longitude = 13.405 };</code></example>
public class CitySuggestionModel
{
    /// <summary>Gets or sets the Open-Meteo external identifier.</summary>
    public long? ExternalId { get; set; }

    /// <summary>Gets or sets the city name.</summary>
    public string Name { get; set; }

    /// <summary>Gets or sets the country name.</summary>
    public string Country { get; set; }

    /// <summary>Gets or sets the ISO country code.</summary>
    public string CountryCode { get; set; }

    /// <summary>Gets or sets the administrative area level 1.</summary>
    public string Admin1 { get; set; }

    /// <summary>Gets or sets the latitude in degrees.</summary>
    /// <example><code>model.Latitude = 52.52;</code></example>
    public double Latitude { get; set; }

    /// <summary>Gets or sets the longitude in degrees.</summary>
    /// <example><code>model.Longitude = 13.405;</code></example>
    public double Longitude { get; set; }

    /// <summary>Gets or sets the IANA timezone identifier.</summary>
    public string TimeZone { get; set; }

    /// <summary>Gets or sets the elevation in meters.</summary>
    public decimal? Elevation { get; set; }
}
