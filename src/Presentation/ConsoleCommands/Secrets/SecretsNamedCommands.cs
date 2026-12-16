// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

/// <summary>Executes a single-key action through the host's Secrets service.</summary>
/// <example><code>secrets info shipping-key</code></example>
public abstract class SecretsNamedConsoleCommand(string name, string description) : SecretsConsoleCommand(name, description)
{
    /// <summary>Gets or sets the name to inspect or change.</summary>
    /// <example><code>command.Key = "shipping-key";</code></example>
    [ConsoleCommandArgument(0, Required = true, Description = "Secret name")]
    public string Key { get; set; }

    /// <inheritdoc />
    protected override bool Management => true;

    /// <inheritdoc />
    /// <example><code>secrets set shipping-key</code></example>
    public override void OnAfterBind(IAnsiConsole console, string[] tokens) =>
        Require(tokens.Length == 3 && SecretNames.IsValid(this.Key), "Supply only a valid secret name. Never include a value.");

    /// <inheritdoc />
    protected sealed override async Task RunAsync(IAnsiConsole console, IServiceProvider services, CancellationToken token)
    {
        var result = await this.ApplyAsync(services.GetRequiredService<ISecretService>(), console, token).ConfigureAwait(false);
        Check(result);
        WriteInfo(console, result.Value);
    }

    /// <summary>Returns the resulting metadata or a bounded failure.</summary>
    protected abstract Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token);
}

/// <summary>Reads metadata only.</summary>
/// <example><code>secrets info shipping-key</code></example>
public sealed class SecretsInfoConsoleCommand() : SecretsNamedConsoleCommand("info", "Inspect one name without displaying its value")
{
    /// <inheritdoc />
    protected override bool Management => false;

    /// <inheritdoc />
    protected override Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token) =>
        service.GetInfoAsync(this.Key, token);
}

/// <summary>Refreshes one cached value and displays only its metadata.</summary>
/// <example><code>secrets refresh shipping-key</code></example>
public sealed class SecretsRefreshConsoleCommand() : SecretsNamedConsoleCommand("refresh", "Read from the provider and refresh the local cache")
{
    /// <inheritdoc />
    protected override Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token) =>
        service.RefreshAsync(this.Key, token);
}

/// <summary>Removes one cached value on the current host.</summary>
/// <example><code>secrets invalidate shipping-key</code></example>
public sealed class SecretsInvalidateConsoleCommand() : SecretsConsoleCommand("invalidate", "Remove one key from the local cache")
{
    /// <summary>Gets or sets the cache entry to invalidate.</summary>
    /// <example><code>command.Key = "shipping-key";</code></example>
    [ConsoleCommandArgument(0, Required = true, Description = "Secret name")]
    public string Key { get; set; }

    /// <inheritdoc />
    protected override bool Management => true;

    /// <inheritdoc />
    protected override async Task RunAsync(IAnsiConsole console, IServiceProvider services, CancellationToken token)
    {
        Check(await services.GetRequiredService<ISecretService>().InvalidateAsync(this.Key, token).ConfigureAwait(false));
        console.WriteLine("Local cache entry invalidated.");
    }
}

/// <summary>Prompts separately for a sensitive text value and checks for concurrent edits.</summary>
/// <example><code>secrets set shipping-key</code></example>
public sealed class SecretsSetConsoleCommand() : SecretsNamedConsoleCommand("set", "Create or replace sensitive text using a private prompt")
{
    /// <inheritdoc />
    protected override async Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token)
    {
        Require(service.AllowSecretOperations, "SecretDenied");
        Require(service.Capabilities.Write, "SecretUnsupported");
        var existing = await service.GetInfoAsync(this.Key, token).ConfigureAwait(false);
        if (existing.IsFailure && SecretFailure.Code(existing) != "SecretMissing")
        {
            return existing;
        }

        var current = existing.IsSuccess ? existing.Value : null;
        Require(current?.IsBinary != true, "SecretTypeMismatch");
        Require(current?.DeletedAt == null, "SecretDeleted");
        Require(current?.Enabled != false, "SecretDisabled");
        Require(this.Browser != null || console.Profile.Capabilities.Interactive, "An interactive prompt is required.");
        var value = this.Browser != null
            ? await this.Browser.ReadSecretAsync(this.Key, token).ConfigureAwait(false)
            : await console.PromptAsync(new TextPrompt<string>("New secret value:").Secret(), token).ConfigureAwait(false);
        Require(!string.IsNullOrEmpty(value), "No value supplied. No change made.");
        var revision = current == null && service.Capabilities.ConditionalCreate ? "" : current?.Revision;
        return await service.SetAsync(this.Key, value, isSecret: true, contentType: current?.ContentType, description: current?.Description,
            expiresAt: current?.ExpiresAt, expectedRevision: revision, cancellationToken: token).ConfigureAwait(false);
    }
}

/// <summary>Enables the current version without extending its expiry.</summary>
/// <example><code>secrets enable shipping-key</code></example>
public sealed class SecretsEnableConsoleCommand() : SecretsNamedConsoleCommand("enable", "Enable the current version")
{
    /// <inheritdoc />
    protected override Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token) =>
        service.EnableAsync(this.Key, cancellationToken: token);
}

/// <summary>Disables the current version without deleting it.</summary>
/// <example><code>secrets disable shipping-key</code></example>
public sealed class SecretsDisableConsoleCommand() : SecretsNamedConsoleCommand("disable", "Disable the current version")
{
    /// <inheritdoc />
    protected override Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token) =>
        service.DisableAsync(this.Key, cancellationToken: token);
}

/// <summary>Deletes a name only after explicit confirmation.</summary>
/// <example><code>secrets delete shipping-key --confirm</code></example>
public sealed class SecretsDeleteConsoleCommand() : SecretsNamedConsoleCommand("delete", "Delete a name with --confirm")
{
    /// <summary>Gets or sets whether deletion was explicitly requested.</summary>
    /// <example><code>command.Confirm = true;</code></example>
    [ConsoleCommandOption("confirm", Required = true, Description = "Confirm deletion")]
    public bool Confirm { get; set; }

    /// <inheritdoc />
    /// <example><code>secrets delete shipping-key --confirm</code></example>
    public override void OnAfterBind(IAnsiConsole console, string[] tokens) =>
        Require(tokens.Length == 4 && this.Confirm, "Use secrets delete NAME --confirm.");

    /// <inheritdoc />
    protected override Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token) =>
        service.DeleteAsync(this.Key, cancellationToken: token);
}

/// <summary>Recovers a deleted key within its recovery period.</summary>
/// <example><code>secrets recover shipping-key</code></example>
public sealed class SecretsRecoverConsoleCommand() : SecretsNamedConsoleCommand("recover", "Recover a deleted name")
{
    /// <inheritdoc />
    protected override Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token) =>
        service.RecoverAsync(this.Key, cancellationToken: token);
}

/// <summary>Copies a retained version into a new current version.</summary>
/// <example><code>secrets restore shipping-key 3 --confirm</code></example>
public sealed class SecretsRestoreConsoleCommand() : SecretsNamedConsoleCommand("restore", "Restore an earlier version with --confirm")
{
    /// <summary>Gets or sets the retained version identifier.</summary>
    /// <example><code>command.Version = "3";</code></example>
    [ConsoleCommandArgument(1, Required = true, Description = "Retained version ID")]
    public string Version { get; set; }

    /// <summary>Gets or sets whether the replacement was explicitly confirmed.</summary>
    /// <example><code>command.Confirm = true;</code></example>
    [ConsoleCommandOption("confirm", Required = true, Description = "Confirm replacement")]
    public bool Confirm { get; set; }

    /// <inheritdoc />
    /// <example><code>secrets restore shipping-key 3 --confirm</code></example>
    public override void OnAfterBind(IAnsiConsole console, string[] tokens) =>
        Require(tokens.Length == 5 && this.Confirm, "Use secrets restore NAME VERSION --confirm.");

    /// <inheritdoc />
    protected override Task<Result<SecretInfo>> ApplyAsync(ISecretService service, IAnsiConsole console, CancellationToken token) =>
        service.RestoreVersionAsync(this.Key, this.Version, cancellationToken: token);
}
