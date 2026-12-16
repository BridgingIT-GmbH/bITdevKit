// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation;

using BridgingIT.DevKit.Common;
using Spectre.Console;

/// <summary>Runs a Secrets command and limits failures to safe messages.</summary>
/// <example><code>secrets status</code></example>
public abstract class SecretsConsoleCommand(string name, string description, params string[] aliases)
    : ConsoleCommandBase(name, description, aliases), IGroupedConsoleCommand
{
    /// <inheritdoc />
    /// <example><code>secrets list</code></example>
    public string GroupName => "secrets";

    /// <inheritdoc />
    /// <example><code>secret info shipping-key</code></example>
    public IReadOnlyCollection<string> GroupAliases => ["secret"];

    /// <summary>Gets whether browser execution requires the Secrets management policy.</summary>
    protected virtual bool Management => false;

    /// <summary>Gets the authorized browser channel, or null for a local terminal.</summary>
    protected ISecretsConsoleClient Browser { get; private set; }

    /// <inheritdoc />
    /// <example><code>await command.ExecuteAsync(console, services, token);</code></example>
    public sealed override Task ExecuteAsync(IAnsiConsole console, IServiceProvider services, CancellationToken cancellationToken = default) =>
        this.ExecuteAsync(console, services, ConsoleCommandExecutionSource.Terminal, cancellationToken);

    /// <inheritdoc />
    /// <example><code>await command.ExecuteAsync(console, services, ConsoleCommandExecutionSource.Web, token);</code></example>
    public async Task ExecuteAsync(IAnsiConsole console, IServiceProvider services, ConsoleCommandExecutionSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            this.Browser = console.Profile.Out as ISecretsConsoleClient;
            if (source == ConsoleCommandExecutionSource.Web || this.Browser != null)
            {
                Require(this.Browser != null && await this.Browser.AuthorizeAsync(this.Management).ConfigureAwait(false), "SecretDenied");
            }

            await this.RunAsync(console, services, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (CommandFailure)
        {
            throw;
        }
        catch (Exception)
        {
            // The executor displays exception messages. Never pass through provider or terminal exceptions.
            throw new CommandFailure("SecretUnavailable");
        }
    }

    /// <summary>Executes the action using the host's registered services.</summary>
    protected abstract Task RunAsync(IAnsiConsole console, IServiceProvider services, CancellationToken token);

    /// <summary>Propagates only recognized failure codes to the command executor.</summary>
    protected static void Check(IResult result)
    {
        if (!result.IsSuccess)
        {
            throw new CommandFailure(SecretFailure.Code(result));
        }
    }

    /// <summary>Rejects unsafe input before invoking a provider.</summary>
    protected static void Require(bool valid, string message)
    {
        if (!valid)
        {
            throw new CommandFailure(message);
        }
    }

    /// <summary>Formats provider metadata for plain text output, removing terminal control characters.</summary>
    protected static string Clean(string text) => text == null ? "-" : string.Concat(text.Where(c => !char.IsControl(c)));

    /// <summary>Displays metadata without values, descriptions, or edit tokens.</summary>
    protected static void WriteInfo(IAnsiConsole console, SecretInfo info)
    {
        var state = info.DeletedAt.HasValue ? "deleted" : info.Enabled ? "enabled" : "disabled";
        var kind = info.IsBinary ? "binary" : "text";
        console.WriteLine($"{Clean(info.Name)}  version={Clean(info.Version)}  {state}  {kind}  sensitive={info.IsSecret}  current={info.IsCurrent}");
        if (info.ExpiresAt.HasValue)
        {
            console.WriteLine($"  Expires {info.ExpiresAt.Value:O}");
        }

        if (info.RecoverUntil.HasValue)
        {
            console.WriteLine($"  Recover until {info.RecoverUntil.Value:O}");
        }
    }

    protected sealed class CommandFailure(string message) : Exception(message);
}
