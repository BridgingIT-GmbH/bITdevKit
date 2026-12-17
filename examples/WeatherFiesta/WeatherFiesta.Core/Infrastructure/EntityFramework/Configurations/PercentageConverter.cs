// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure;

using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

/// <summary>Stores humidity and cloud cover in percent units, so 65.5 represents 65.5%.</summary>
/// <example><code>builder.Property(x => x.Humidity).HasConversion&lt;PercentageConverter&gt;();</code></example>
public sealed class PercentageConverter() : ValueConverter<Percentage, decimal>(
    percentage => percentage.Value,
    value => Percentage.FromPercent(value).ThrowIfFailed().Value,
    new ConverterMappingHints(precision: 9, scale: 6));
