// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;

/// <summary>Composes independent API key, authorization and client identity assignments.</summary>
/// <example><code>client.WithApiKeyFromSecret("shipping-key").WithAccessToken("shipping-token");</code></example>
public sealed class HttpAuthenticationOptions
{
    internal sealed record Credential(string Literal = null, string Secret = null, IConfiguration Source = null, string Path = null)
    {
        /// <summary>Omits source details and credential values.</summary>
        /// <example><code>var safe = credential.ToString();</code></example>
        public override string ToString() => "[redacted]";
    }

    internal sealed record ApiKey(ApiKeyLocation Location, string Name, Credential Value);

    internal sealed record Authorization(string Token = null, string User = null, Credential Password = null);

    internal ApiKey key;
    internal Authorization authorization;
    internal string certificate;
    internal bool conflict;

    internal void SetKey(ApiKeyLocation location, string name, Credential value) =>
        this.Assign(ref this.key, new ApiKey(location, name ?? (location == ApiKeyLocation.Query ? "apikey" : "X-Api-Key"), value));

    internal void SetAuthorization(Authorization value) => this.Assign(ref this.authorization, value);

    internal void SetCertificate(string name) => this.Assign(ref this.certificate, name ?? "");

    internal static HttpAuthenticationOptions Resolve(IConfiguration section, HttpAuthenticationOptions code)
    {
        var result = new HttpAuthenticationOptions
        {
            key = code.key,
            authorization = code.authorization,
            certificate = code.certificate ?? section?["ClientCertificate"],
            conflict = code.conflict
        };

        if (section == null)
        {
            return result;
        }

        if (result.key == null && section.GetSection("ApiKey").Exists())
        {
            var header = section["ApiKey:HeaderName"];
            var query = section["ApiKey:QueryParameterName"];
            var location = query == null ? ApiKeyLocation.Header : ApiKeyLocation.Query;
            if (section["ApiKey:Location"] is { } configured)
            {
                result.conflict |= !Enum.TryParse(configured, true, out location) ||
                    !string.Equals(configured, location.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            result.conflict |= (header != null && location != ApiKeyLocation.Header) ||
                (query != null && location != ApiKeyLocation.Query);
            result.SetKey(location, query ?? header, Read("ApiKey", "Value", "Secret"));
        }

        if (result.authorization == null)
        {
            if (section["AccessToken"] is { } token)
            {
                result.SetAuthorization(new Authorization(Token: token));
            }

            var basic = section.GetSection("Basic").Exists() ? "Basic" : "BasicAuthentication";
            if (section.GetSection(basic).Exists())
            {
                result.SetAuthorization(new Authorization(User: section[$"{basic}:UserName"],
                    Password: Read(basic, "Password", "PasswordSecret")));
            }
        }

        return result;

        Credential Read(string path, string valueKey, string secretKey)
        {
            var secret = section[$"{path}:{secretKey}"];
            var valuePath = path == "ApiKey" && section[path] != null ? path : $"{path}:{valueKey}";
            result.conflict |= secret != null && section[valuePath] != null;
            return secret != null ? new Credential(Secret: secret) : new Credential(Source: section, Path: valuePath);
        }
    }

    private void Assign<T>(ref T target, T value) where T : class
    {
        this.conflict |= target != null && !Equals(target, value);
        target = value;
    }
}
