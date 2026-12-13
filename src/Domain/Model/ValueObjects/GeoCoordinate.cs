// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

using System.Globalization;

/// <summary>Represents a finite latitude and longitude pair in degrees.</summary>
/// <remarks>Coordinates retain their precision. Equality compares coordinate components without geographic rounding.</remarks>
/// <example><code>var location = GeoCoordinate.FromDegrees(52.52, 13.405);</code></example>
[JsonFactory(nameof(Latitude), nameof(Longitude))]
public sealed class GeoCoordinate : ValueObject
{
    private GeoCoordinate(double latitude, double longitude) => (this.Latitude, this.Longitude) = (latitude, longitude);

    /// <summary>Gets latitude in degrees, between -90 and 90 inclusive.</summary>
    /// <example><code>var latitude = location.Latitude;</code></example>
    public double Latitude { get; }

    /// <summary>Gets longitude in degrees, between -180 and 180 inclusive.</summary>
    /// <example><code>var longitude = location.Longitude;</code></example>
    public double Longitude { get; }

    /// <summary>Creates a coordinate from valid finite degree values.</summary>
    /// <example><code>var location = GeoCoordinate.Create(52.52, 13.405);</code></example>
    public static Result<GeoCoordinate> Create(double latitude, double longitude) =>
        !double.IsFinite(latitude) || !double.IsFinite(longitude) || latitude is < -90 or > 90 || longitude is < -180 or > 180
            ? Result<GeoCoordinate>.Failure("Supply finite latitude between -90 and 90 and longitude between -180 and 180 degrees.")
            : Result<GeoCoordinate>.Success(new GeoCoordinate(latitude == 0 ? 0 : latitude, longitude == 0 ? 0 : longitude));

    /// <summary>Creates a coordinate with explicitly named degree units.</summary>
    /// <example><code>var location = GeoCoordinate.FromDegrees(52.52, 13.405);</code></example>
    public static Result<GeoCoordinate> FromDegrees(double latitude, double longitude) => Create(latitude, longitude);

    /// <summary>Combines latitude followed by longitude into a hash code.</summary>
    /// <example><code>var unique = locations.ToHashSet();</code></example>
    public override int GetHashCode() => HashCode.Combine(this.Latitude, this.Longitude);

    /// <summary>Returns both degree values in invariant round-trip format.</summary>
    /// <example><code>var text = location.ToString();</code></example>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{this.Latitude:R}, {this.Longitude:R}");

    /// <inheritdoc/>
    protected override IEnumerable<object> GetAtomicValues() => [this.Latitude, this.Longitude];
}
