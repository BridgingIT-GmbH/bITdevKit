// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Catalog;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Represents a case-insensitive catalog stock-keeping code in its canonical uppercase form.</summary>
/// <remarks>The sample catalog allows 1 to 32 ASCII letters or digits with single hyphens between nonempty groups.</remarks>
/// <example><code>var sku = Sku.Create(" sku-1024 ").Value; // SKU-1024</code></example>
public sealed class Sku : SingleValueObject<string>
{
    private Sku(string value) : base(value) { }

    /// <summary>Normalizes a code and rejects blank, oversized, or malformed stock-keeping codes.</summary>
    /// <example><code>var sku = Sku.Create("tape-clear-50");</code></example>
    public static Result<Sku> Create(string input)
    {
        var value = input?.Trim().ToUpperInvariant();
        return string.IsNullOrEmpty(value) || value.Length > 32 || value[0] == '-' || value[^1] == '-' ||
            value.Contains("--", StringComparison.Ordinal) || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')
                ? Result<Sku>.Failure("A SKU needs 1 to 32 ASCII letters or digits, with single hyphens between groups.")
                : Result<Sku>.Success(new Sku(value));
    }

    /// <summary>Returns the normalized stock-keeping code.</summary>
    /// <example><code>var code = sku.ToString();</code></example>
    public override string ToString() => this.Value;
}
