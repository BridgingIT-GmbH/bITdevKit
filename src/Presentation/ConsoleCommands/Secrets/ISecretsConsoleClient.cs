// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation;

/// <summary>Supplies authorization and private input and download channels for a browser console invocation.</summary>
/// <example><code>var client = console.Profile.Out as ISecretsConsoleClient;</code></example>
public interface ISecretsConsoleClient
{
    /// <summary>Checks the current caller's read and, when needed, management policies.</summary>
    /// <example><code>var allowed = await client.AuthorizeAsync(management: true);</code></example>
    Task<bool> AuthorizeAsync(bool management);

    /// <summary>Asks only the invoking browser for a text value, returning null on cancel.</summary>
    /// <example><code>var text = await client.ReadSecretAsync("shipping-key", token);</code></example>
    Task<string> ReadSecretAsync(string name, CancellationToken token);

    /// <summary>Sends the new key directly to the caller without console output or session replay.</summary>
    /// <example><code>await client.DownloadKeyAsync(key, token);</code></example>
    Task DownloadKeyAsync(string key, CancellationToken token);
}
