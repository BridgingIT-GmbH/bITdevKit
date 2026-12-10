// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

/// <summary>Represents an absolute HTTP or HTTPS address without embedded credentials.</summary>
/// <remarks>
/// Scheme, host, default ports, dot segments, and escape spelling are canonicalized using BCL URI handling.
/// Paths, query strings, query order, and fragments remain significant to ordinal value equality.
/// </remarks>
/// <example><code>var website = WebAddress.Create("HTTPS://Example.COM:443/orders#details");</code></example>
public sealed class WebAddress : SingleValueObject<string>
{
    private WebAddress(string value) : base(value) { }

    /// <summary>Creates a canonical absolute web address, or fails for an unsupported or malformed address.</summary>
    /// <example><code>var website = WebAddress.Create("https://supplier.example/catalog");</code></example>
    public static Result<WebAddress> Create(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || address.Host.Length == 0 || address.UserInfo.Length != 0)
        {
            return Result<WebAddress>.Failure("Supply an absolute HTTP or HTTPS address without credentials or control characters.");
        }

        try
        {
            var canonical = new UriBuilder(address) { Host = address.IdnHost.ToLowerInvariant() }.Uri.AbsoluteUri;
            return Result<WebAddress>.Success(new WebAddress(NormalizeEscapes(canonical)));
        }
        catch (ArgumentException)
        {
            return Result<WebAddress>.Failure("Supply a valid web address and host.");
        }
        catch (UriFormatException)
        {
            return Result<WebAddress>.Failure("Supply a valid web address and host.");
        }
    }

    /// <summary>Creates a BCL URI from the canonical address.</summary>
    /// <example><code>var uri = website.ToUri();</code></example>
    public Uri ToUri() => new(this.Value, UriKind.Absolute);

    /// <summary>Returns the canonical web address, including its query and fragment.</summary>
    /// <example><code>var text = website.ToString();</code></example>
    public override string ToString() => this.Value;

    private static string NormalizeEscapes(string value)
    {
        if (!value.Contains('%'))
        {
            return value;
        }

        var characters = value.ToCharArray();
        for (var index = 0; index < characters.Length - 2; index++)
        {
            if (characters[index] == '%' && char.IsAsciiHexDigit(characters[index + 1]) && char.IsAsciiHexDigit(characters[index + 2]))
            {
                characters[index + 1] = char.ToUpperInvariant(characters[index + 1]);
                characters[index + 2] = char.ToUpperInvariant(characters[index + 2]);
                index += 2;
            }
        }

        return new string(characters);
    }
}
