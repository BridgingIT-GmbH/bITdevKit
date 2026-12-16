// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Net;

/// <summary>Handles bearer rejection without renewing on unrelated challenges or replaying an unsafe body.</summary>
/// <example><code>client.WithAccessToken("shipping-token");</code></example>
public static class BearerChallengeHandler
{
    internal static async Task<bool> HandleChallengeAsync(HttpOperation operation, HttpResponseMessage response, CancellationToken token)
    {
        var credentials = operation.credentials;
        if (response.StatusCode != HttpStatusCode.Unauthorized || credentials.bearer == null ||
            !response.Headers.WwwAuthenticate.Any(h =>
                h.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && IsInvalidToken(h.Parameter)))
        {
            return false;
        }

        var replay = operation.canAuthenticate && operation.replays == 0;
        var replacement = await credentials.provider.RejectAsync(operation.client.auth.authorization.Token, credentials.bearer,
            operation.simulation is not (null or "Latency"), operation.replays == 0, token).ConfigureAwait(false);
        if (!replay || replacement.IsFailure || replacement.Value == null) { return false; }

        credentials.bearer = replacement.Value;
        operation.replays++;
        if (credentials.provider is AccessTokenProvider tokens) { tokens.RecordReplay(); }

        return true;
    }

    private static bool IsInvalidToken(string parameters)
    {
        if (string.IsNullOrEmpty(parameters)) { return false; }

        var quoted = false;
        var start = 0;
        for (var index = 0; index <= parameters.Length; index++)
        {
            if (index < parameters.Length)
            {
                if (quoted && parameters[index] == '\\') { index++; continue; }

                if (parameters[index] == '"') { quoted = !quoted; }

                if (quoted || parameters[index] != ',') { continue; }
            }

            var part = parameters.AsSpan(start, index - start);
            var separator = part.IndexOf('=');
            if (separator > 0 && part[..separator].Trim().Equals("error", StringComparison.OrdinalIgnoreCase))
            {
                var value = part[(separator + 1)..].Trim();
                return value is "invalid_token" or "\"invalid_token\"";
            }

            start = index + 1;
        }

        return false;
    }
}
