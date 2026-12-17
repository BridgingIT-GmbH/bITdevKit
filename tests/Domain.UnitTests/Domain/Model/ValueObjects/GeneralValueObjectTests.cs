// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Globalization;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Exercises the reusable scalar, temporal, monetary, and geographic value contracts.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~GeneralValueObjectTests</code></example>
[UnitTest("Domain")]
public class GeneralValueObjectTests
{
    /// <summary>Equivalent readings in either unit use the same Celsius value for comparison.</summary>
    /// <example><code>var freezing = Temperature.FromFahrenheit(32).Value;</code></example>
    [Theory]
    [InlineData(-273.15, -459.67)]
    [InlineData(-40, -40)]
    [InlineData(0, 32)]
    [InlineData(20, 68)]
    [InlineData(100, 212)]
    public void Temperature_EquivalentReadings_ShareCelsiusValue(double celsius, double fahrenheit)
    {
        var sut = Temperature.FromCelsius(celsius).Value;
        var equivalent = Temperature.FromFahrenheit(fahrenheit).Value;

        sut.Value.ShouldBe(celsius);
        sut.Celsius.ShouldBe(celsius);
        sut.Fahrenheit.ShouldBe(fahrenheit, 1e-12);
        equivalent.ShouldBe(sut);
        equivalent.GetHashCode().ShouldBe(sut.GetHashCode());
        (sut < Temperature.Create(double.BitIncrement(celsius)).Value).ShouldBeTrue();
    }

    /// <summary>Rejects non-finite readings and values below absolute zero in either unit.</summary>
    /// <example><code>Temperature.Create(-274).IsFailure.ShouldBeTrue();</code></example>
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-500)]
    public void Temperature_InvalidReading_ReturnsFailure(double input)
    {
        Temperature.Create(input).IsFailure.ShouldBeTrue();
        Temperature.FromCelsius(input).IsFailure.ShouldBeTrue();
        Temperature.FromFahrenheit(input).IsFailure.ShouldBeTrue();
    }

    /// <summary>Retains the original precision and normalizes signed zero.</summary>
    /// <example><code>var text = Temperature.Create(-0.0).Value.ToString();</code></example>
    [Fact]
    public void Temperature_Display_UsesInvariantCelsius()
    {
        Temperature.Create(-0.0).Value.ToString().ShouldBe("0 °C");
        Temperature.Create(-12.3456789012345).Value.ToString().ShouldBe("-12.3456789012345 °C");
        Temperature.Create(double.BitDecrement(-273.15)).IsFailure.ShouldBeTrue();
        Temperature.FromFahrenheit(double.BitDecrement(-459.67)).IsFailure.ShouldBeTrue();
    }

    /// <summary>Keeps percent and fraction input explicit and supports unbounded decimal percentages.</summary>
    /// <example><code>var saving = Percentage.FromPercent(15m).Value.Of(200m);</code></example>
    [Fact]
    public void Percentage_ConversionsAndArithmetic_PreservePercentUnits()
    {
        var sut = Percentage.FromPercent(15m).Value;

        sut.ShouldBe(Percentage.FromFraction(0.15m).Value);
        sut.Fraction.ShouldBe(0.15m);
        sut.Of(200m).ShouldBe(30m);
        sut.Increase(200m).ShouldBe(230m);
        sut.Decrease(200m).ShouldBe(170m);
        sut.ToString().ShouldBe("15%");
        Percentage.Create(-5m).Value.Increase(200m).ShouldBe(190m);
        Percentage.Create(150m).Value.Of(200m).ShouldBe(300m);
        Percentage.Create(0m).Value.Of(200m).ShouldBe(0m);
        Percentage.Create(100m).Value.Of(200m).ShouldBe(200m);
        (Percentage.Create(-5m).Value < Percentage.Create(0m).Value).ShouldBeTrue();
        Percentage.FromFraction(decimal.MaxValue).IsFailure.ShouldBeTrue();
        Percentage.Create(decimal.MaxValue).IsSuccess.ShouldBeTrue();
    }

    /// <summary>Trims the edges while preserving case and internal whitespace.</summary>
    /// <example><code>var text = NonBlankString.Create("  Packing  tape  ");</code></example>
    [Theory]
    [InlineData("  Packing  tape  ", "Packing  tape")]
    [InlineData("\u00a0Café\u00a0", "Café")]
    [InlineData("First\nSecond", "First\nSecond")]
    public void NonBlankString_ValidText_PreservesMeaningfulCharacters(string input, string expected)
    {
        var sut = NonBlankString.Create(input).Value;

        sut.Value.ShouldBe(expected);
        sut.ToString().ShouldBe(expected);
        sut.ShouldBe(NonBlankString.Create(expected).Value);
        NonBlankString.Create("Tape").Value.ShouldNotBe(NonBlankString.Create("tape").Value);
    }

    /// <summary>Rejects absent or whitespace-only text.</summary>
    /// <example><code>NonBlankString.Create(" ").IsFailure</code></example>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    [InlineData("\u00a0")]
    public void NonBlankString_BlankInput_ReturnsFailure(string input)
    {
        NonBlankString.Create(input).IsFailure.ShouldBeTrue();
    }

    /// <summary>Normalizes instants to UTC and makes adjacent slots non-overlapping.</summary>
    /// <example><code>var slot = TimeInterval.Create(start, start.AddHours(2)).Value;</code></example>
    [Fact]
    public void TimeInterval_BoundariesAndOffsets_UseHalfOpenUtcIntervals()
    {
        var start = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(2));
        var sut = TimeInterval.Create(start, start.AddHours(2)).Value;
        var same = TimeInterval.Create(start.ToOffset(TimeSpan.FromHours(-5)), start.AddHours(2).ToOffset(TimeSpan.FromHours(-5))).Value;
        var next = TimeInterval.Create(start.AddHours(2), start.AddHours(3)).Value;
        var overlap = TimeInterval.Create(start.AddHours(1), start.AddHours(3)).Value;

        sut.Start.Offset.ShouldBe(TimeSpan.Zero);
        sut.End.Offset.ShouldBe(TimeSpan.Zero);
        sut.Duration.ShouldBe(TimeSpan.FromHours(2));
        sut.ShouldBe(same);
        sut.GetHashCode().ShouldBe(same.GetHashCode());
        sut.Contains(start).ShouldBeTrue();
        sut.Contains(start.AddHours(2).AddTicks(-1)).ShouldBeTrue();
        sut.Contains(start.AddHours(2)).ShouldBeFalse();
        sut.Contains(start.AddTicks(-1)).ShouldBeFalse();
        sut.Overlaps(next).ShouldBeFalse();
        sut.IsAdjacentTo(next).ShouldBeTrue();
        next.IsAdjacentTo(sut).ShouldBeTrue();
        sut.Intersection(next).IsFailure.ShouldBeTrue();
        sut.Overlaps(overlap).ShouldBeTrue();
        sut.Intersection(overlap).Value.Duration.ShouldBe(TimeSpan.FromHours(1));
        overlap.Intersection(sut).Value.ShouldBe(sut.Intersection(overlap).Value);
        sut.Intersection(sut).Value.ShouldBe(sut);
        sut.Intersection(null).IsFailure.ShouldBeTrue();
        sut.Overlaps(null).ShouldBeFalse();
        sut.IsAdjacentTo(null).ShouldBeFalse();
        TimeInterval.Create(start, start).IsFailure.ShouldBeTrue();
        TimeInterval.Create(start, start.AddTicks(-1)).IsFailure.ShouldBeTrue();
        TimeInterval.Create(DateTimeOffset.MinValue, DateTimeOffset.MinValue.AddTicks(1)).Value.Duration.ShouldBe(TimeSpan.FromTicks(1));
    }

    /// <summary>Canonicalizes web addresses without folding case-sensitive paths, queries, or fragments.</summary>
    /// <example><code>var website = WebAddress.Create("HTTPS://Example.COM:443/orders");</code></example>
    [Theory]
    [InlineData(" HTTPS://Example.COM:443 ", "https://example.com/")]
    [InlineData("http://Example.COM:80/a/../Orders?id=One#Details", "http://example.com/Orders?id=One#Details")]
    [InlineData("https://BÜCHER.example/Orders", "https://xn--bcher-kva.example/Orders")]
    [InlineData("https://example.com/a%2fb", "https://example.com/a%2Fb")]
    [InlineData("https://[2001:DB8::1]:443/orders", "https://[2001:db8::1]/orders")]
    public void WebAddress_ValidInput_ReturnsCanonicalAddress(string input, string expected)
    {
        var sut = WebAddress.Create(input).Value;

        sut.Value.ShouldBe(expected);
        sut.ToString().ShouldBe(expected);
        sut.ToUri().IsAbsoluteUri.ShouldBeTrue();
        sut.ShouldBe(WebAddress.Create(expected).Value);
        sut.GetHashCode().ShouldBe(WebAddress.Create(expected).Value.GetHashCode());
    }

    /// <summary>Rejects non-web schemes, relative paths, credentials, missing hosts, and control characters.</summary>
    /// <example><code>WebAddress.Create("/orders").IsFailure</code></example>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("/orders")]
    [InlineData("example.com")]
    [InlineData("ftp://example.com/orders")]
    [InlineData("file:///tmp/orders")]
    [InlineData("mailto:buyer@example.com")]
    [InlineData("https://")]
    [InlineData("https://user:password@example.com/")]
    [InlineData("https://example.com/\r\norders")]
    public void WebAddress_InvalidInput_ReturnsFailure(string input)
    {
        WebAddress.Create(input).IsFailure.ShouldBeTrue();
    }

    /// <summary>Keeps path casing, query ordering, and fragment content in link identity.</summary>
    /// <example><code>var equal = first == second;</code></example>
    [Fact]
    public void WebAddress_Equality_PreservesSignificantComponents()
    {
        var sut = WebAddress.Create("https://example.com/Orders?a=1&b=2#Details").Value;

        sut.ShouldNotBe(WebAddress.Create("https://example.com/orders?a=1&b=2#Details").Value);
        sut.ShouldNotBe(WebAddress.Create("https://example.com/Orders?b=2&a=1#Details").Value);
        sut.ShouldNotBe(WebAddress.Create("https://example.com/Orders?a=1&b=2#details").Value);
        sut.ShouldNotBe(WebAddress.Create("https://example.com/Orders?a=1&b=2").Value);
    }

    /// <summary>Converts matching money with caller-selected rounding and supports inverse and identity rates.</summary>
    /// <example><code>var converted = rate.Convert(amount, 2, MidpointRounding.ToEven);</code></example>
    [Fact]
    public void ExchangeRate_Conversion_RespectsCurrenciesPrecisionAndRounding()
    {
        var sut = ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.005m).Value;
        var amount = Money.Create(1m, Currency.Euro);

        sut.Convert(amount).Value.Amount.ShouldBe(1.005m);
        sut.Convert(amount).Value.Currency.ShouldBe(Currency.UsDollar);
        sut.Convert(amount, 2, MidpointRounding.ToEven).Value.Amount.ShouldBe(1.00m);
        sut.Convert(amount, 2, MidpointRounding.AwayFromZero).Value.Amount.ShouldBe(1.01m);
        sut.Convert(Money.Create(-1m, Currency.Euro)).Value.Amount.ShouldBe(-1.005m);
        sut.Convert(Money.Zero(Currency.Euro)).Value.IsZero().ShouldBeTrue();
        var inverse = ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 2m).Value.Invert().Value;
        inverse.FromCurrency.ShouldBe(Currency.UsDollar);
        inverse.ToCurrency.ShouldBe(Currency.Euro);
        inverse.Convert(Money.Create(2m, Currency.UsDollar)).Value.Amount.ShouldBe(1m);
        ExchangeRate.Create(Currency.Euro, Currency.Euro, 1m).Value.Convert(amount).Value.ShouldBe(amount);
    }

    /// <summary>Reports invalid rates, source mismatches, invalid rounding settings, and decimal overflow.</summary>
    /// <example><code>var failed = rate.Convert(Money.Create(1m, Currency.UsDollar));</code></example>
    [Fact]
    public void ExchangeRate_InvalidInputs_ReturnFailures()
    {
        var sut = ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 2m).Value;
        var amount = Money.Create(1m, Currency.Euro);

        ExchangeRate.Create(null, Currency.UsDollar, 1m).IsFailure.ShouldBeTrue();
        ExchangeRate.Create(Currency.Euro, null, 1m).IsFailure.ShouldBeTrue();
        ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 0m).IsFailure.ShouldBeTrue();
        ExchangeRate.Create(Currency.Euro, Currency.UsDollar, -1m).IsFailure.ShouldBeTrue();
        ExchangeRate.Create(Currency.Euro, Currency.Euro, 2m).IsFailure.ShouldBeTrue();
        sut.Convert(null).IsFailure.ShouldBeTrue();
        sut.Convert(Money.Create(1m, Currency.UsDollar)).IsFailure.ShouldBeTrue();
        sut.Convert(amount, -1, MidpointRounding.ToEven).IsFailure.ShouldBeTrue();
        sut.Convert(amount, 29, MidpointRounding.ToEven).IsFailure.ShouldBeTrue();
        sut.Convert(amount, 2, (MidpointRounding)99).IsFailure.ShouldBeTrue();
        sut.Convert(Money.Create(decimal.MaxValue, Currency.Euro)).IsFailure.ShouldBeTrue();
        ExchangeRate.Create(Currency.Euro, Currency.UsDollar, decimal.MaxValue).Value.Invert().IsFailure.ShouldBeTrue();
    }

    /// <summary>Accepts coordinate boundaries and preserves component precision.</summary>
    /// <example><code>var location = GeoCoordinate.FromDegrees(52.52, 13.405);</code></example>
    [Theory]
    [InlineData(-90d, -180d)]
    [InlineData(90d, 180d)]
    [InlineData(52.52d, 13.405d)]
    [InlineData(0d, 0d)]
    public void GeoCoordinate_ValidDegrees_PreservesCoordinates(double latitude, double longitude)
    {
        var sut = GeoCoordinate.FromDegrees(latitude, longitude).Value;

        sut.Latitude.ShouldBe(latitude);
        sut.Longitude.ShouldBe(longitude);
        sut.ShouldBe(GeoCoordinate.Create(latitude, longitude).Value);
        sut.GetHashCode().ShouldBe(GeoCoordinate.Create(latitude, longitude).Value.GetHashCode());
        GeoCoordinate.Create(52.52, 13.405).Value.ShouldNotBe(GeoCoordinate.Create(double.BitIncrement(52.52), 13.405).Value);
    }

    /// <summary>Rejects non-finite and out-of-range degree values.</summary>
    /// <example><code>GeoCoordinate.Create(91, 0).IsFailure</code></example>
    [Theory]
    [InlineData(-90.01d, 0d)]
    [InlineData(90.01d, 0d)]
    [InlineData(0d, -180.01d)]
    [InlineData(0d, 180.01d)]
    [InlineData(double.NaN, 0d)]
    [InlineData(0d, double.NaN)]
    [InlineData(double.PositiveInfinity, 0d)]
    [InlineData(0d, double.NegativeInfinity)]
    public void GeoCoordinate_InvalidDegrees_ReturnsFailure(double latitude, double longitude)
    {
        GeoCoordinate.Create(latitude, longitude).IsFailure.ShouldBeTrue();
    }

    /// <summary>Uses the bundled assigned code set, independently of current culture.</summary>
    /// <example><code>var country = CountryCode.Create(" de ");</code></example>
    [Fact]
    public void CountryCode_CatalogAndNormalization_UsesAssignedCodes()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var sut = CountryCode.Create(" in ").Value;

            sut.Value.ShouldBe("IN");
            sut.Name.ShouldBe("India");
            sut.ToString().ShouldBe("IN");
            CountryCode.SupportedCodes.Count.ShouldBe(249);
            foreach (var code in CountryCode.SupportedCodes)
            {
                CountryCode.Create(code.ToLowerInvariant()).Value.Value.ShouldBe(code);
                CountryCode.Create(code).Value.Name.ShouldNotBeNullOrWhiteSpace();
            }

            foreach (var code in new[] { "DE", "US", "JP", "BR", "ZA", "AU", "GB", "AQ", "AX", "BQ", "CW", "SX", "SS", "PS", "TW" })
            {
                CountryCode.Create(code).IsSuccess.ShouldBeTrue();
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    /// <summary>Exposes English display metadata while retaining the normalized code as identity.</summary>
    /// <example><code>CountryCode.Create(" de ").Value.Name.ShouldBe("Germany");</code></example>
    [Theory]
    [InlineData("de", "DE", "Germany")]
    [InlineData(" us ", "US", "United States")]
    [InlineData("GB", "GB", "United Kingdom")]
    [InlineData("CI", "CI", "Côte d'Ivoire")]
    [InlineData("TR", "TR", "Türkiye")]
    [InlineData("KR", "KR", "South Korea")]
    [InlineData("TW", "TW", "Taiwan")]
    public void CountryCode_Name_ReturnsEnglishDisplayName(string input, string code, string name)
    {
        var sut = CountryCode.Create(input).Value;

        sut.Value.ShouldBe(code);
        sut.Name.ShouldBe(name);
        sut.ToString().ShouldBe(code);
        sut.ShouldBe(CountryCode.Create(code).Value);
        sut.GetHashCode().ShouldBe(CountryCode.Create(code).Value.GetHashCode());
    }

    /// <summary>Rejects unknown, reserved, retired, and non-alpha-2 codes.</summary>
    /// <example><code>CountryCode.Create("ZZ").IsFailure</code></example>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("D")]
    [InlineData("DEU")]
    [InlineData("ZZ")]
    [InlineData("UK")]
    [InlineData("EU")]
    [InlineData("XK")]
    [InlineData("SU")]
    [InlineData("AN")]
    public void CountryCode_UnassignedInput_ReturnsFailure(string input)
    {
        CountryCode.Create(input).IsFailure.ShouldBeTrue();
    }
}
