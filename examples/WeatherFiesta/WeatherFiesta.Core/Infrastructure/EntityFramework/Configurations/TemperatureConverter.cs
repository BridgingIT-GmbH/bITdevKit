// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure;

using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

/// <summary>Stores an immutable temperature as a double in degrees Celsius.</summary>
/// <example><code>builder.Property(x => x.Temperature).HasConversion&lt;TemperatureConverter&gt;();</code></example>
public sealed class TemperatureConverter() : ValueConverter<Temperature, double>(
    temperature => temperature.Celsius,
    celsius => Temperature.FromCelsius(celsius).ThrowIfFailed().Value);
