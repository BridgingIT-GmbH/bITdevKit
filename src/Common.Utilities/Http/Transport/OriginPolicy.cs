// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>Approves a resolved destination against a fixed set of HTTP origins.</summary>
/// <example><code>var allowed = OriginPolicy.Approve(destination, client.BaseAddress, trustedOrigins);</code></example>
public static class OriginPolicy
{
    /// <summary>Checks scheme, IDN host and effective port, rejecting user information and TLS downgrades.</summary>
    /// <example><code>if (!OriginPolicy.Approve(target, origin, [], true)) return;</code></example>
    public static bool Approve(Uri destination, Uri baseAddress, IEnumerable<string> trustedOrigins, bool requireHttps = false)
    {
        if (!IsValid(destination) || (baseAddress != null && !IsValid(baseAddress)) ||
            ((requireHttps || baseAddress?.Scheme == Uri.UriSchemeHttps) && destination.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        return SameOrigin(baseAddress, destination) || trustedOrigins?.Any(value =>
            Uri.TryCreate(value, UriKind.Absolute, out var trusted) && IsValid(trusted) &&
            trusted.PathAndQuery == "/" && trusted.Fragment.Length == 0 && SameOrigin(trusted, destination)) == true;
    }

    internal static bool IsValid(Uri address) =>
        address is { IsAbsoluteUri: true, Scheme: "http" or "https", UserInfo.Length: 0, Host.Length: > 0 };

    private static bool SameOrigin(Uri left, Uri right) =>
        left != null && left.Scheme == right.Scheme && left.Port == right.Port &&
        string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase);
}
