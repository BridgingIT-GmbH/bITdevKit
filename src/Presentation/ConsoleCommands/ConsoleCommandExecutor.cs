// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation;

using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

/// <summary>
/// Executes registered console commands from terminal and web frontends.
/// </summary>
/// <example>
/// <code>
/// await executor.ExecuteAsync("health", console, services, ConsoleCommandExecutionSource.Terminal);
/// </code>
/// </example>
public sealed class ConsoleCommandExecutor
{
    /// <summary>
    /// Executes a command line against registered <see cref="IConsoleCommand" /> instances.
    /// </summary>
    public async Task<ConsoleCommandExecutionResult> ExecuteAsync(
        string commandLine,
        IAnsiConsole console,
        IServiceProvider services,
        ConsoleCommandExecutionSource source,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return ConsoleCommandExecutionResult.Success();
        }

        var tokens = SplitArgs(commandLine);
        return await this.ExecuteAsync(tokens, console, services, source, commandLine, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes pre-tokenized command arguments against registered <see cref="IConsoleCommand" /> instances.
    /// </summary>
    /// <param name="tokens">The command tokens to execute.</param>
    /// <param name="console">The console used for command output.</param>
    /// <param name="services">The service provider that contains registered commands.</param>
    /// <param name="source">The command execution source.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The command execution result.</returns>
    public async Task<ConsoleCommandExecutionResult> ExecuteAsync(
        string[] tokens,
        IAnsiConsole console,
        IServiceProvider services,
        ConsoleCommandExecutionSource source,
        CancellationToken cancellationToken = default)
        => await this.ExecuteAsync(tokens, console, services, source, BuildCommandLine(tokens), cancellationToken).ConfigureAwait(false);

    private async Task<ConsoleCommandExecutionResult> ExecuteAsync(
        string[] tokens,
        IAnsiConsole console,
        IServiceProvider services,
        ConsoleCommandExecutionSource source,
        string historyLine,
        CancellationToken cancellationToken = default)
    {
        if (tokens.Length == 0)
        {
            return ConsoleCommandExecutionResult.Success();
        }

        var primary = tokens[0];
        using var scope = services.CreateScope();
        var all = scope.ServiceProvider.GetServices<IConsoleCommand>().ToList();
        var consumed = 1;
        IConsoleCommand cmd = null;
        var groupMatches = all.OfType<IGroupedConsoleCommand>()
            .SelectMany(command => new[] { command.GroupName }.Concat(command.GroupAliases ?? [])
                .Select(name => new { Command = command, Name = name, Parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries) }))
            .Where(match => match.Parts.Length <= tokens.Length && match.Parts.SequenceEqual(tokens.Take(match.Parts.Length), StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var groupLength = groupMatches.Length == 0 ? 0 : groupMatches.Max(match => match.Parts.Length);
        var groupedCandidates = groupMatches.Where(match => match.Parts.Length == groupLength).Select(match => match.Command).Distinct().ToList();

        if (groupedCandidates.Count != 0)
        {
            if (tokens.Length == groupLength)
            {
                ConsoleCommandHistory.Append(historyLine);
                var table = new Table().Border(TableBorder.Minimal).Title($"[bold cyan]{primary} (group) subcommands[/]");
                table.AddColumn("Sub");
                table.AddColumn("Description");
                foreach (var sc in groupedCandidates.OrderBy(c => c.Name))
                {
                    table.AddRow(sc.Name, sc.Description);
                }

                console.Write(table);
                return ConsoleCommandExecutionResult.Success();
            }

            var sub = tokens[groupLength];
            consumed = groupLength + 1;
            cmd = groupedCandidates.FirstOrDefault(c => c.Matches(sub));
            if (cmd is null)
            {
                var error = $"Unknown subcommand '{sub}' for group '{primary}'.";
                console.MarkupLine($"[yellow]{Markup.Escape(error)}[/]");
                return ConsoleCommandExecutionResult.Failure(error);
            }
        }
        else
        {
            cmd = all.FirstOrDefault(c => c is not IGroupedConsoleCommand && c.Matches(primary));
        }

        if (cmd is null)
        {
            const string error = "Unknown command. Type help for list.";
            console.MarkupLine("[yellow]Unknown command[/]. Type [bold]help[/] for list.");
            return ConsoleCommandExecutionResult.Failure(error);
        }

        if (source == ConsoleCommandExecutionSource.Web && !cmd.IsWebConsoleEnabled)
        {
            const string error = "Command is not available in the web console.";
            console.MarkupLine("[yellow]Command is not available in the web console.[/]");
            return ConsoleCommandExecutionResult.Failure(error);
        }

        console.MarkupLine("[cyan]=== " + (cmd is IGroupedConsoleCommand gc ? gc.GroupName + " " + cmd.Name : cmd.Name) + " ===[/][grey] " + cmd.Description + "[/]");

        var bindTokens = tokens.Skip(consumed).ToArray();
        var (ok, errors) = ConsoleCommandBinder.TryBind(cmd, bindTokens);
        if (!ok)
        {
            foreach (var error in errors)
            {
                console.MarkupLine("[red]" + Markup.Escape(error) + "[/]");
            }

            ConsoleCommandBinder.WriteHelp(console, cmd, detailed: true);
            return ConsoleCommandExecutionResult.Failure(errors.FirstOrDefault() ?? "Command arguments are invalid.");
        }

        try
        {
            cmd.OnAfterBind(console, tokens);
        }
        catch (Exception ex)
        {
            console.MarkupLine("[red]Post-bind validation failed:[/] " + ex.Message);
            return ConsoleCommandExecutionResult.Failure("Post-bind validation failed: " + ex.Message);
        }

        try
        {
            if (cmd is not HistoryClearConsoleCommand)
            {
                ConsoleCommandHistory.Append(historyLine);
            }

            await cmd.ExecuteAsync(console, scope.ServiceProvider, source, cancellationToken);
            return ConsoleCommandExecutionResult.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            console.MarkupLine("[yellow]Command cancelled.[/]");
            return ConsoleCommandExecutionResult.Failure("Command cancelled.");
        }
        catch (Exception ex)
        {
            console.MarkupLine("[red]Command failed:[/] " + ex.Message);
            return ConsoleCommandExecutionResult.Failure("Command failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Splits a raw command line into tokens honoring quoted segments.
    /// </summary>
    public static string[] SplitArgs(string commandLine)
    {
        var list = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in commandLine)
        {
            switch (ch)
            {
                case '"':
                    inQuotes = !inQuotes;
                    break;
                case ' ' when !inQuotes:
                    if (current.Length > 0)
                    {
                        list.Add(current.ToString());
                        current.Clear();
                    }

                    break;
                default:
                    current.Append(ch);
                    break;
            }
        }

        if (current.Length > 0)
        {
            list.Add(current.ToString());
        }

        return list.ToArray();
    }

    private static string BuildCommandLine(IEnumerable<string> tokens) =>
        string.Join(' ', tokens.Select(EscapeToken));

    private static string EscapeToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return "\"\"";
        }

        return token.Any(char.IsWhiteSpace)
            ? $"\"{token.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
            : token;
    }
}

/// <summary>
/// Represents the result of executing a console command.
/// </summary>
/// <param name="Succeeded">A value indicating whether execution completed successfully.</param>
/// <param name="Error">The error message when execution failed.</param>
public sealed record ConsoleCommandExecutionResult(bool Succeeded, string Error)
{
    /// <summary>
    /// Creates a successful execution result.
    /// </summary>
    /// <returns>The successful execution result.</returns>
    public static ConsoleCommandExecutionResult Success()
        => new(true, null);

    /// <summary>
    /// Creates a failed execution result.
    /// </summary>
    /// <param name="error">The error message.</param>
    /// <returns>The failed execution result.</returns>
    public static ConsoleCommandExecutionResult Failure(string error)
        => new(false, error);
}
