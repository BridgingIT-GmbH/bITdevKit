// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

/// <summary>Represents nonblank text with surrounding whitespace removed.</summary>
/// <remarks>Casing and internal whitespace are preserved. Length and format policies belong to domain-specific types.</remarks>
/// <example><code>var name = NonBlankString.Create("  Packing tape  ");</code></example>
public sealed class NonBlankString : SingleValueObject<string>
{
    private NonBlankString(string value) : base(value) { }

    /// <summary>Creates trimmed text, or fails when the input is null, empty, or whitespace-only.</summary>
    /// <example><code>var name = NonBlankString.Create("Packing tape");</code></example>
    public static Result<NonBlankString> Create(string value) => string.IsNullOrWhiteSpace(value)
        ? Result<NonBlankString>.Failure("Supply nonblank text.")
        : Result<NonBlankString>.Success(new NonBlankString(value.Trim()));

    /// <summary>Returns the normalized text.</summary>
    /// <example><code>var text = name.ToString();</code></example>
    public override string ToString() => this.Value;
}
