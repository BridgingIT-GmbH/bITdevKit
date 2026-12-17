// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

using System.Globalization;
using System.Text.Json.Serialization;

/// <summary>Represents a temperature at or above absolute zero, stored in degrees Celsius.</summary>
/// <remarks>Equality and ordering use the unrounded Celsius value.</remarks>
/// <example><code>var freezing = Temperature.FromCelsius(0).Value;</code></example>
public sealed class Temperature : ComparableSingleValueObject<double>
{
    private Temperature(double celsius) : base(celsius) { }

    /// <summary>Gets the stored temperature in degrees Celsius.</summary>
    /// <example><code>var celsius = Temperature.FromFahrenheit(68).Value.Celsius; // 20</code></example>
    [JsonIgnore]
    public double Celsius => this.Value;

    /// <summary>Gets the equivalent temperature in degrees Fahrenheit.</summary>
    /// <example><code>var fahrenheit = Temperature.FromCelsius(20).Value.Fahrenheit; // 68</code></example>
    [JsonIgnore]
    public double Fahrenheit => this.Value * 1.8 + 32;

    /// <summary>Creates a temperature from a finite Celsius reading of at least -273.15.</summary>
    /// <example><code>var reading = Temperature.Create(-5.25);</code></example>
    public static Result<Temperature> Create(double value) =>
        !double.IsFinite(value) || value < -273.15
            ? Result<Temperature>.Failure("Supply a finite temperature at or above absolute zero (-273.15 °C).")
            : Result<Temperature>.Success(new Temperature(value == 0 ? 0 : value));

    /// <summary>Creates a temperature from degrees Celsius.</summary>
    /// <example><code>var reading = Temperature.FromCelsius(21.5);</code></example>
    public static Result<Temperature> FromCelsius(double celsius) => Create(celsius);

    /// <summary>Creates a temperature from degrees Fahrenheit.</summary>
    /// <example><code>var reading = Temperature.FromFahrenheit(68);</code></example>
    public static Result<Temperature> FromFahrenheit(double fahrenheit) => Create((fahrenheit - 32) / 1.8);

    /// <summary>Returns the invariant Celsius reading with its unit.</summary>
    /// <example><code>var text = Temperature.Create(21.5).Value.ToString(); // 21.5 °C</code></example>
    public override string ToString() => this.Value.ToString("R", CultureInfo.InvariantCulture) + " °C";
}
