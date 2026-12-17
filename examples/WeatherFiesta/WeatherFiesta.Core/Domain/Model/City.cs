// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;

/// <summary>
/// Represents a city entity with geographic metadata and current weather data.
/// </summary>
/// <example><code>var city = City.Create("Berlin", countryCode, "Europe/Berlin", location);</code></example>
[DebuggerDisplay("Id={Id}, Name={Name}, Country={CountryCode}")]
[TypedEntityId<Guid>]
public class City : ActiveEntity<City, CityId>, IAuditable, IConcurrency, ISoftDeletable
{
    /// <summary>Gets or sets the city name.</summary>
    public string Name { get; private set; }

    /// <summary>Gets the city's assigned ISO 3166-1 alpha-2 code.</summary>
    /// <example><code>var code = city.CountryCode.Value;</code></example>
    public CountryCode CountryCode { get; private set; }

    /// <summary>Gets or sets the IANA timezone identifier.</summary>
    public string TimeZone { get; private set; }

    /// <summary>Gets the city's latitude and longitude in degrees.</summary>
    /// <example><code>var latitude = city.Location.Latitude;</code></example>
    public GeoCoordinate Location { get; private set; }

    /// <summary>Gets or sets the elevation in meters above sea level.</summary>
    public decimal? Elevation { get; private set; }

    /// <summary>Gets or sets the external identifier from the geocoding provider (Open-Meteo).</summary>
    public long? ExternalId { get; set; }

    /// <summary>Gets or sets the most recent current weather data for this city.</summary>
    public CurrentWeather CurrentWeather { get; set; }

    /// <summary>Gets or sets the audit state tracking creation, updates, and soft deletes.</summary>
    public AuditState AuditState { get; set; } = new();

    /// <inheritdoc />
    public bool? Deleted => this.AuditState?.Deleted;

    /// <inheritdoc />
    public void SetDeleted(bool value = true)
    {
        this.AuditState ??= new AuditState();
        if (value)
        {
            this.AuditState.SetDeleted();
        }
        else
        {
            this.AuditState.SetUndeleted();
        }
    }

    /// <summary>Gets or sets the concurrency version for optimistic concurrency control.</summary>
    public Guid ConcurrencyVersion { get; set; }

    private City() { } // EF Core

    /// <summary>
    /// Creates a new <see cref="City"/> instance with the specified parameters.
    /// </summary>
    /// <param name="name">The city name.</param>
    /// <param name="countryCode">The ISO country code.</param>
    /// <param name="timeZone">The IANA timezone identifier.</param>
    /// <param name="location">The geographic location.</param>
    /// <param name="externalId">The optional external geocoding identifier.</param>
    /// <param name="elevation">The optional elevation in meters.</param>
    /// <returns>A new <see cref="City"/> instance.</returns>
    /// <example><code>var city = City.Create("Berlin", countryCode, "Europe/Berlin", location);</code></example>
    public static City Create(string name, CountryCode countryCode, string timeZone, GeoCoordinate location, long? externalId = null, decimal? elevation = null)
    {
        ArgumentNullException.ThrowIfNull(countryCode);

        return new City
        {
            Name = name,
            CountryCode = countryCode,
            TimeZone = timeZone,
            Location = location,
            ExternalId = externalId,
            Elevation = elevation
        };
    }

    /// <summary>
    /// Changes the city metadata and location.
    /// </summary>
    /// <param name="name">The city name.</param>
    /// <param name="countryCode">The ISO country code.</param>
    /// <param name="timeZone">The IANA timezone identifier.</param>
    /// <param name="location">The geographic location.</param>
    /// <param name="elevation">The optional elevation in meters.</param>
    /// <returns>A result containing this city when the change succeeds.</returns>
    /// <example><code>var result = city.ChangeDetails("Berlin", countryCode, "Europe/Berlin", location);</code></example>
    public Result<City> ChangeDetails(string name, CountryCode countryCode, string timeZone, GeoCoordinate location, decimal? elevation = null)
    {
        ArgumentNullException.ThrowIfNull(countryCode);

        this.Name = name;
        this.CountryCode = countryCode;
        this.TimeZone = timeZone;
        this.Location = location;
        this.Elevation = elevation;

        return Result<City>.Success(this);
    }
}
