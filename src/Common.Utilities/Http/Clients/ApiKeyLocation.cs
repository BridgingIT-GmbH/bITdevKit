// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Specifies where the HTTP client sends an API key.</summary>
/// <example><code>client.WithApiKeyFromSecret("weather-key", ApiKeyLocation.Query);</code></example>
public enum ApiKeyLocation
{
    /// <summary>Sends the key in a request header named X-Api-Key by default.</summary>
    Header,

    /// <summary>Sends the key in a query parameter named apikey by default. Use only when required by the API.</summary>
    Query
}
