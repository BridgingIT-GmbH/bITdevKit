// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text;

/// <summary>Represents one validated mailbox address without a display name or comments.</summary>
/// <remarks>
/// Surrounding whitespace is trimmed. The local part retains its spelling and case. DNS domains are
/// converted to lowercase ASCII using IDNA, and IP address literals use their canonical form.
/// Equality uses the resulting address. Validation checks syntax and SMTP byte limits without checking delivery.
/// DevKit JSON options reconstruct the address through <see cref="Create"/>.
/// </remarks>
/// <example><code>var email = EmailAddress.Create(" Buyer@EXAMPLE.COM "); // Buyer@example.com</code></example>
public sealed class EmailAddress : SingleValueObject<string>
{
    private const int MaxLocalPartBytes = 64;
    private const string InvalidAddressMessage = "Enter a single valid email address without a display name or comments.";

    /// <summary>Defines the maximum UTF-8 byte count of the normalized mailbox address.</summary>
    /// <example><code>var maximum = EmailAddress.MaxLength; // 254</code></example>
    public const int MaxLength = 254;

    private EmailAddress(string value) : base(value) { }

    /// <summary>Validates and normalizes a single mailbox address.</summary>
    /// <param name="input">An address such as Buyer@example.com. Control characters are rejected.</param>
    /// <returns>A validated address, or a failure describing invalid syntax or excessive length.</returns>
    /// <example><code>var email = EmailAddress.Create("Buyer@BÜCHER.example"); // Buyer@xn--bcher-kva.example</code></example>
    public static Result<EmailAddress> Create(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Any(char.IsControl))
        {
            return Result<EmailAddress>.Failure(InvalidAddressMessage);
        }

        var trimmed = input.Trim();
        if (trimmed.Length > MaxLength || !MailAddress.TryCreate(trimmed, out var mailbox) ||
            !string.Equals(mailbox.Address, trimmed, StringComparison.Ordinal))
        {
            return Result<EmailAddress>.Failure(InvalidAddressMessage);
        }

        var localPart = mailbox.User;
        if (!localPart.StartsWith('"') && (localPart.StartsWith('.') || localPart.EndsWith('.') || localPart.Contains("..", StringComparison.Ordinal)))
        {
            return Result<EmailAddress>.Failure(InvalidAddressMessage);
        }

        string domain;
        try
        {
            domain = NormalizeDomain(mailbox.Host);
        }
        catch (ArgumentException)
        {
            return Result<EmailAddress>.Failure(InvalidAddressMessage);
        }

        if (domain is null)
        {
            return Result<EmailAddress>.Failure(InvalidAddressMessage);
        }

        var normalized = $"{localPart}@{domain}";
        if (Encoding.UTF8.GetByteCount(localPart) > MaxLocalPartBytes || Encoding.UTF8.GetByteCount(normalized) > MaxLength)
        {
            return Result<EmailAddress>.Failure("Email addresses allow at most 64 UTF-8 bytes before @ and 254 bytes overall.");
        }

        return Result<EmailAddress>.Success(new EmailAddress(normalized));
    }

    /// <summary>Returns the normalized mailbox address.</summary>
    /// <example><code>var text = email.ToString();</code></example>
    public override string ToString() => this.Value;

    private static string NormalizeDomain(string host)
    {
        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            var literal = host[1..^1];
            var ipv6 = literal.StartsWith("IPv6:", StringComparison.OrdinalIgnoreCase);
            if (!IPAddress.TryParse(ipv6 ? literal[5..] : literal, out var address) ||
                ipv6 != (address.AddressFamily == AddressFamily.InterNetworkV6))
            {
                return null;
            }

            return ipv6 ? $"[IPv6:{address}]" : $"[{address}]";
        }

        var domain = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host);
        return !domain.EndsWith('.') && Uri.CheckHostName(domain) == UriHostNameType.Dns
            ? domain.ToLowerInvariant()
            : null;
    }
}
