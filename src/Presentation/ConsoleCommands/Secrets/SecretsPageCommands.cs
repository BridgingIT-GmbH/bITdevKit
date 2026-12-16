// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

/// <summary>Shows one metadata page and the continuation for the same query.</summary>
/// <example><code>secrets list --take 10</code></example>
public abstract class SecretsPageConsoleCommand(string name, string description) : SecretsConsoleCommand(name, description)
{
    /// <summary>Gets or sets the maximum page size, from 1 to 1000.</summary>
    /// <example><code>secrets list --take 20</code></example>
    [ConsoleCommandOption("take", Description = "Page size (1-1000)", Default = 50)]
    public int Take { get; set; } = 50;

    /// <summary>Gets or sets the continuation returned by the previous page.</summary>
    /// <example><code>command.After = page.ContinuationToken;</code></example>
    [ConsoleCommandOption("after", Description = "Continuation from the same query")]
    public string After { get; set; }

    /// <inheritdoc />
    protected sealed override async Task RunAsync(IAnsiConsole console, IServiceProvider services, CancellationToken token)
    {
        Require(this.Take is >= 1 and <= 1000, "Use a page size from 1 to 1000.");
        var result = await this.LoadAsync(services.GetRequiredService<ISecretService>(),
            new(PageSize: this.Take, ContinuationToken: this.After), token).ConfigureAwait(false);
        Check(result);
        var page = result.Value;
        foreach (var item in page.Items)
        {
            WriteInfo(console, item);
        }

        console.WriteLine($"Entries: {page.Items.Count}" + (page.IsPartial ? " (partial results)" : ""));
        if (page.ContinuationToken != null)
        {
            console.WriteLine($"Next page: --after=\"{Clean(page.ContinuationToken)}\"");
        }
    }

    /// <summary>Queries the selected metadata collection.</summary>
    protected abstract Task<Result<SecretPage>> LoadAsync(ISecretService service, SecretQuery query, CancellationToken token);
}

/// <summary>Lists current or recoverable deleted keys without reading their values.</summary>
/// <example><code>secrets list --prefix shipping-</code></example>
public sealed class SecretsListConsoleCommand() : SecretsPageConsoleCommand("list", "List current or deleted names and metadata")
{
    /// <summary>Gets or sets the name prefix.</summary>
    /// <example><code>secrets list --prefix shipping-</code></example>
    [ConsoleCommandOption("prefix", Description = "Name prefix")]
    public string Prefix { get; set; }

    /// <summary>Gets or sets whether to show deleted names and recovery deadlines.</summary>
    /// <example><code>secrets list --deleted</code></example>
    [ConsoleCommandOption("deleted", Description = "List deleted names")]
    public bool Deleted { get; set; }

    /// <inheritdoc />
    protected override Task<Result<SecretPage>> LoadAsync(ISecretService service, SecretQuery query, CancellationToken token) =>
        this.Deleted ? service.ListDeletedAsync(query with { Prefix = this.Prefix }, token)
            : service.ListAsync(query with { Prefix = this.Prefix }, token);
}

/// <summary>Lists retained versions of one secret.</summary>
/// <example><code>secrets versions shipping-key</code></example>
public sealed class SecretsVersionsConsoleCommand() : SecretsPageConsoleCommand("versions", "List retained versions for a name")
{
    /// <summary>Gets or sets the name whose versions to inspect.</summary>
    /// <example><code>command.Key = "shipping-key";</code></example>
    [ConsoleCommandArgument(0, Required = true, Description = "Secret name")]
    public string Key { get; set; }

    /// <inheritdoc />
    protected override Task<Result<SecretPage>> LoadAsync(ISecretService service, SecretQuery query, CancellationToken token) =>
        service.ListVersionsAsync(this.Key, query, token);
}
