// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Security.Cryptography;
using System.Text;

/// <summary>Protects the canonical identities shared by persisted records, resources, and cursors.</summary>
/// <example><code>tests.Hash_PreservesLengthPrefixedUtf8Identity();</code></example>
public sealed class MetricsStorageIdentityTests
{
    /// <summary>Preserves null, empty, delimiter, Unicode, and pooled-buffer identities exactly.</summary>
    /// <example><code>tests.Hash_PreservesLengthPrefixedUtf8Identity();</code></example>
    [Fact]
    public void Hash_PreservesLengthPrefixedUtf8Identity()
    {
        var inputs = new[]
        {
            Array.Empty<string>(), new[] { (string)null, string.Empty, "abc" },
            new[] { "a:b", "日本語", "😀", "\ud800", "1234567890" },
            new[] { new string('x', 2048), "尾" }
        };
        foreach (var parts in inputs)
        {
            var canonical = string.Concat(parts.Select(part => part is null ? "-1:" : part.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + part));
            var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
            MetricsStorageIdentity.Hash(parts).ShouldBe(expected);
        }
    }
}
