// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

using System.Globalization;
using System.Text.Json.Serialization;

/// <summary>Represents a decimal percentage, where a value of 15 means fifteen percent.</summary>
/// <remarks>Negative values and values above 100 are valid. Domain-specific types can impose narrower bounds.</remarks>
/// <example><code>var saving = Percentage.FromPercent(15m).Value.Of(200m); // 30</code></example>
public sealed class Percentage : ComparableSingleValueObject<decimal>
{
    private Percentage(decimal value) : base(value) { }

    /// <summary>Gets the fraction represented by this percentage.</summary>
    /// <example><code>var fraction = Percentage.Create(15m).Value.Fraction; // 0.15</code></example>
    [JsonIgnore]
    public decimal Fraction => this.Value / 100m;

    /// <summary>Creates a percentage from a value expressed in percent.</summary>
    /// <example><code>var rate = Percentage.Create(15m);</code></example>
    public static Result<Percentage> Create(decimal value) => Result<Percentage>.Success(new Percentage(value));

    /// <summary>Creates a percentage with explicit percent units.</summary>
    /// <example><code>var rate = Percentage.FromPercent(15m);</code></example>
    public static Result<Percentage> FromPercent(decimal value) => Create(value);

    /// <summary>Creates a percentage from a fraction, or fails if conversion exceeds decimal capacity.</summary>
    /// <example><code>var rate = Percentage.FromFraction(0.15m); // 15 percent</code></example>
    public static Result<Percentage> FromFraction(decimal fraction)
    {
        try
        {
            return Create(fraction * 100m);
        }
        catch (OverflowException)
        {
            return Result<Percentage>.Failure("The fraction is too large to represent as a decimal percentage.");
        }
    }

    /// <summary>Calculates this percentage of an amount without business rounding.</summary>
    /// <example><code>var saving = rate.Of(200m);</code></example>
    public decimal Of(decimal amount) => amount * this.Fraction;

    /// <summary>Increases an amount by this percentage.</summary>
    /// <example><code>var increased = Percentage.Create(15m).Value.Increase(200m); // 230</code></example>
    public decimal Increase(decimal amount) => amount + this.Of(amount);

    /// <summary>Decreases an amount by this percentage.</summary>
    /// <example><code>var reduced = Percentage.Create(15m).Value.Decrease(200m); // 170</code></example>
    public decimal Decrease(decimal amount) => amount - this.Of(amount);

    /// <summary>Returns the invariant percent value followed by a percent sign.</summary>
    /// <example><code>var text = Percentage.Create(15m).Value.ToString(); // 15%</code></example>
    public override string ToString() => this.Value.ToString(CultureInfo.InvariantCulture) + "%";
}
