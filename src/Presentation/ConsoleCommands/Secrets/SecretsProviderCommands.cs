// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation;

using System.Security.Cryptography;
using System.Text;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Spectre.Console;

/// <summary>Shows the configured provider and the most recent availability check without accessing the store.</summary>
/// <example><code>secrets status</code></example>
public sealed class SecretsStatusConsoleCommand() : SecretsConsoleCommand("status", "Show provider, permissions, cache, encryption and last health check", "provider")
{
    /// <inheritdoc />
    protected override Task RunAsync(IAnsiConsole console, IServiceProvider services, CancellationToken token)
    {
        var status = services.GetRequiredService<SecretStatusProvider>().GetStatus();
        var capabilities = status.Capabilities;
        console.WriteLine($"Provider: {Clean(status.Provider)}  Configuration error: {status.ConfigurationError}");
        console.WriteLine($"Last health check: {Clean(status.Health)}  {status.CheckedAt:O}");
        console.WriteLine($"Writes allowed: {status.AllowSecretOperations}  Cache enabled: {status.CacheEnabled}");
        console.WriteLine($"Supports read={capabilities.Read} list={capabilities.List} write={capabilities.Write} versions={capabilities.Versions} recovery={capabilities.Recovery}");
        console.WriteLine($"Encryption: {Clean(status.EncryptionMode)}  Rewrap: {Clean(status.RewrapStatus)}");
        return Task.CompletedTask;
    }
}

/// <summary>Checks only the configured provider using the host's Secrets readiness check.</summary>
/// <example><code>secrets health</code></example>
public sealed class SecretsHealthConsoleCommand() : SecretsConsoleCommand("health", "Check provider availability without reading a secret")
{
    /// <inheritdoc />
    protected override async Task RunAsync(IAnsiConsole console, IServiceProvider services, CancellationToken token)
    {
        var health = services.GetRequiredService<HealthCheckService>();
        var report = await health.CheckHealthAsync(check => check.Name == "Secrets", token).ConfigureAwait(false);
        Require(report.Entries.ContainsKey("Secrets"), "Secrets health check unavailable.");
        console.WriteLine(report.Status.ToString());
        Require(report.Status != HealthStatus.Unhealthy, "SecretUnavailable");
    }
}

/// <summary>Counts retained plaintext and encrypted versions by key identifier.</summary>
/// <example><code>secrets encryption</code></example>
public sealed class SecretsEncryptionConsoleCommand() : SecretsConsoleCommand("encryption", "Count retained versions by encryption key")
{
    /// <inheritdoc />
    protected override async Task RunAsync(IAnsiConsole console, IServiceProvider services, CancellationToken token)
    {
        var result = await services.GetRequiredService<ISecretService>().GetEncryptionSummaryAsync(token).ConfigureAwait(false);
        Check(result);
        console.WriteLine($"Encryption enabled: {result.Value.Enabled}  Plaintext versions: {result.Value.Plaintext}");
        foreach (var (id, count) in result.Value.ByKey)
        {
            console.WriteLine($"Key {Clean(id)}: {count}");
        }
    }
}

/// <summary>Creates a new file containing one configuration-ready master key without changing the configured provider.</summary>
/// <example><code>secrets generate-key /private/shipping.key</code></example>
public sealed class SecretsGenerateKeyConsoleCommand() : SecretsConsoleCommand("generate-key", "Write a new Base64 master key to a new private file")
{
    /// <summary>Gets or sets the target file in a directory restricted to the intended identity.</summary>
    /// <example><code>command.Path = "/private/shipping.key";</code></example>
    [ConsoleCommandArgument(0, Description = "New file in a protected directory (terminal only)")]
    public string Path { get; set; }

    /// <inheritdoc />
    /// <example><code>secrets generate-key /private/shipping.key</code></example>
    public override void OnAfterBind(IAnsiConsole console, string[] tokens) =>
        Require(tokens.Length <= 3, "Supply at most one new file path.");

    /// <inheritdoc />
    protected override bool Management => true;

    /// <inheritdoc />
    protected override async Task RunAsync(IAnsiConsole console, IServiceProvider services, CancellationToken token)
    {
        if (this.Browser != null)
        {
            Require(this.Path == null, "Omit the path to download the key in this browser.");
            await this.Browser.DownloadKeyAsync(SecretEncryption.GenerateMasterKey(), token).ConfigureAwait(false);
            console.WriteLine("Master key download requested.");
            return;
        }

        Require(!string.IsNullOrWhiteSpace(this.Path), "Supply a new key file path in a protected directory.");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var bytes = Encoding.ASCII.GetBytes(SecretEncryption.GenerateMasterKey());
        try
        {
            await using var file = new FileStream(this.Path, options);
            await file.WriteAsync(bytes, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CommandFailure("Cannot create a new key file. Choose an unused path in a writable directory.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        console.WriteLine("Created a master key file. Store its contents under Secrets:Encryption:Keys with a new key ID.");
    }
}
