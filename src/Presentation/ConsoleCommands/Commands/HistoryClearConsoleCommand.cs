// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation;

using System.Collections.Generic;
using Spectre.Console;

/// <summary>
/// Removes saved commands from the host's shared history.
/// </summary>
/// <example><code>history clear</code></example>
public class HistoryClearConsoleCommand : ConsoleCommandBase, IGroupedConsoleCommand
{
    /// <summary>
    /// Gets the group name.
    /// </summary>
    public string GroupName => "history";

    /// <summary>
    /// Gets the group aliases.
    /// </summary>
    public IReadOnlyCollection<string> GroupAliases => ["hist"];

    /// <summary>Gets or sets the number of recent entries to preserve. The default clears all history.</summary>
    /// <example><code>history clear --keep-last 5</code></example>
    [ConsoleCommandOption("keep-last", Alias = "k", Description = "Keep last N entries", Default = 0)]
    public int KeepLast { get; set; }

    /// <summary>
    /// Initializes a new instance of the <c>HistoryClearConsoleCommand</c> class.
    /// </summary>
    /// <example><code>var command = new HistoryClearConsoleCommand();</code></example>
    public HistoryClearConsoleCommand() : base("clear", "Clear command history (optionally keep last N)") { }

    /// <inheritdoc/>
    /// <example><code>await command.ExecuteAsync(console, services);</code></example>
    public override Task ExecuteAsync(IAnsiConsole console, IServiceProvider services, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(this.KeepLast);
        if (!ConsoleCommandHistory.TryClearKeepLast(this.KeepLast))
        {
            throw new IOException("Unable to clear saved history. Check access to the history file.");
        }

        console.MarkupLine(this.KeepLast > 0 ? $"[green]History trimmed to {ConsoleCommandHistory.GetAll().Count} entries.[/]" : "[green]History fully cleared.[/]");

        return Task.CompletedTask;
    }
}
