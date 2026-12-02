// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

/// <summary>Maps hexadecimal SHA-256 lookup hashes to their compact binary representation.</summary>
/// <example><code>StorageLookupHashConfiguration.Configure(builder.Property(row => row.NameHash));</code></example>
public static class StorageLookupHashConfiguration
{
    private static readonly ValueConverter<string, byte[]> Converter = new(
        hex => Convert.FromHexString(hex),
        digest => Convert.ToHexStringLower(digest));

    /// <summary>Stores all 32 digest bytes using the relational provider's native binary type.</summary>
    /// <param name="property">The hexadecimal lookup hash property.</param>
    /// <returns>The configured property builder.</returns>
    /// <example><code>StorageLookupHashConfiguration.Configure(builder.Property(row => row.NameHash));</code></example>
    public static PropertyBuilder<string> Configure(PropertyBuilder<string> property) =>
        property.HasConversion(Converter).HasMaxLength(32).IsFixedLength();
}
