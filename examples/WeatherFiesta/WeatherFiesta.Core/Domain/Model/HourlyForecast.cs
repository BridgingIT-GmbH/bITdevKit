// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;

/// <summary>
/// Represents an hourly weather forecast entry within a daily forecast.
/// </summary>
/// <example><code>var hour = new HourlyForecast { Hour = 12 };</code></example>
public class HourlyForecast
{
    /// <summary>Gets or sets the identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the hour of the forecast (0-23).</summary>
    public int Hour { get; set; }

    /// <summary>Gets or sets the temperature in degrees Celsius.</summary>
    /// <example><code>var celsius = hour.Temperature.Celsius;</code></example>
    public Temperature Temperature { get; set; }

    /// <summary>Gets or sets the relative humidity percentage.</summary>
    /// <example><code>var percent = hour.RelativeHumidity.Value;</code></example>
    public Percentage RelativeHumidity { get; set; }

    /// <summary>Gets or sets the apparent (feels-like) temperature in degrees Celsius.</summary>
    /// <example><code>var celsius = hour.ApparentTemperature.Celsius;</code></example>
    public Temperature ApparentTemperature { get; set; }

    /// <summary>Gets or sets the precipitation probability percentage.</summary>
    public int PrecipitationProbability { get; set; }

    /// <summary>Gets or sets the precipitation amount in mm.</summary>
    public decimal Precipitation { get; set; }

    /// <summary>Gets or sets the WMO weather condition code.</summary>
    public int WeatherCode { get; set; }

    /// <summary>Gets or sets the wind speed in km/h.</summary>
    public decimal WindSpeed { get; set; }

    /// <summary>Gets or sets the wind direction in degrees.</summary>
    public int WindDirection { get; set; }

    /// <summary>Gets or sets the wind gusts in km/h.</summary>
    public decimal WindGusts { get; set; }

    /// <summary>Gets or sets the cloud cover percentage.</summary>
    /// <example><code>var percent = hour.CloudCover.Value;</code></example>
    public Percentage CloudCover { get; set; }

    /// <summary>Gets or sets the visibility in meters.</summary>
    public decimal Visibility { get; set; }

    /// <summary>Gets or sets a value indicating whether it is daytime.</summary>
    public bool IsDay { get; set; }
}
