// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.UnitTests.Modules.Core.Domain.Rules;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core;

/// <summary>Checks rule thresholds against the measured temperature before display rounding.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~WeatherRuleEngineTests</code></example>
public sealed class WeatherRuleEngineTests
{
    /// <summary>Extreme heat starts strictly above 40 °C and records the original reading.</summary>
    /// <example><code>tests.EvaluateAlerts_ExtremeHeat_UsesUnroundedCelsius();</code></example>
    [Fact]
    public void EvaluateAlerts_ExtremeHeat_UsesUnroundedCelsius()
    {
        var limit = Temperature.FromFahrenheit(104).ThrowIfFailed().Value;
        var above = Temperature.FromCelsius(double.BitIncrement(40)).ThrowIfFailed().Value;

        WeatherRuleEngine.EvaluateAlerts(0, 0m, limit).ShouldBeEmpty();
        var alert = WeatherRuleEngine.EvaluateAlerts(0, 0m, above).ShouldHaveSingleItem();

        alert.Type.ShouldBe(AlertType.ExtremeHeat);
        alert.Temperature.ShouldBe(above);
    }

    /// <summary>Freezing and extreme cold retain their distinct recommendation levels.</summary>
    /// <example><code>tests.EvaluateRecommendations_Cold_UsesCelsiusThresholds();</code></example>
    [Fact]
    public void EvaluateRecommendations_Cold_UsesCelsiusThresholds()
    {
        var humidity = Percentage.FromPercent(50).ThrowIfFailed().Value;
        var cold = Temperature.FromCelsius(-10).ThrowIfFailed().Value;
        var extreme = Temperature.FromCelsius(-10.001).ThrowIfFailed().Value;

        var caution = WeatherRuleEngine.EvaluateRecommendations(0, cold, 0m, humidity, 0m, 0, 0m);
        var warning = WeatherRuleEngine.EvaluateRecommendations(0, extreme, 0m, humidity, 0m, 0, 0m);

        caution.Single(r => r.Category == RecommendationCategory.Temperature).Severity.ShouldBe(RecommendationSeverity.Caution);
        warning.Single(r => r.Category == RecommendationCategory.Temperature).Severity.ShouldBe(RecommendationSeverity.Warning);
    }

    /// <summary>Checks that warm conditions trigger the humidity warning only above 80%.</summary>
    /// <example><code>tests.EvaluateRecommendations_FractionalHumidity_UsesStrictThreshold();</code></example>
    [Fact]
    public void EvaluateRecommendations_FractionalHumidity_UsesStrictThreshold()
    {
        // Arrange
        var warm = Temperature.FromCelsius(26).ThrowIfFailed().Value;
        var limit = Percentage.FromPercent(80).ThrowIfFailed().Value;
        var above = Percentage.FromPercent(80.25m).ThrowIfFailed().Value;

        // Act
        var atLimit = WeatherRuleEngine.EvaluateRecommendations(0, warm, 0m, limit, 0m, 0, 0m);
        var overLimit = WeatherRuleEngine.EvaluateRecommendations(0, warm, 0m, above, 0m, 0, 0m);

        // Assert
        atLimit.ShouldNotContain(item => item.Title == "High humidity");
        overLimit.Single(item => item.Title == "High humidity").Message.ShouldContain($"{80.25m}%");
    }
}
