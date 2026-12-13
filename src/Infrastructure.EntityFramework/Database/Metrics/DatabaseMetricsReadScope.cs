// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Data.Common;
using System.Transactions;

/// <summary>Owns one independent connection and enforces a single deadline across native reads.</summary>
/// <example><code>return await DatabaseMetricsReadScope.OpenAsync(request, create, classify, read, token);</code></example>
public sealed class DatabaseMetricsReadScope
{
    private static readonly AsyncLocal<Action<string, DbCommand>> Observer = new();
    private readonly DatabaseMetricsReadRequest request;
    private readonly Func<Exception, string> classify;
    private readonly long started;
    private readonly CancellationToken cancellation;
    private readonly CancellationToken deadline;
    private readonly List<DatabaseMetricsGroup> groups = [];
    private DbConnection connection;

    private DatabaseMetricsReadScope(DatabaseMetricsReadRequest request, Func<Exception, string> classify, long started,
        CancellationToken cancellation, CancellationToken deadline)
    {
        this.request = request;
        this.classify = classify;
        this.started = started;
        this.cancellation = cancellation;
        this.deadline = deadline;
    }

    /// <summary>Opens, reads and disposes before returning. Caller cancellation propagates. Native failures become bounded reason codes.</summary>
    /// <example><code>var result = await DatabaseMetricsReadScope.OpenAsync(request, create, classify, read, token);</code></example>
    public static async Task<DatabaseMetricsReadResult> OpenAsync(
        DatabaseMetricsReadRequest request,
        Func<int, DbConnection> create,
        Func<Exception, string> classify,
        Func<DatabaseMetricsReadScope, Task> read,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Timeout <= TimeSpan.Zero)
        {
            return DatabaseMetricsReadResult.Failed(request, "timeout");
        }

        var started = request.TimeProvider.GetTimestamp();
        using var deadline = new CancellationDeadline(request.Timeout, request.TimeProvider);
        using var registration = cancellationToken.Register(deadline.Cancel);
        var scope = new DatabaseMetricsReadScope(request, classify, started, cancellationToken, deadline.Token);
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        try
        {
            await using var connection = create(Seconds(scope.Remaining()));
            scope.connection = connection;
            scope.Remaining();
            Observer.Value?.Invoke("open", null);
            await connection.OpenAsync(deadline.Token).ConfigureAwait(false);
            await read(scope).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return new(request, scope.groups, scope.Reason(exception));
        }
        finally
        {
            Observer.Value?.Invoke("disposed", null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(request, scope.groups);
    }

    /// <summary>Captures an independent observation after its last command, discarding the result if the deadline has passed.</summary>
    /// <example><code>await scope.ExecuteGroupAsync("sizes", () => ReadSizesAsync(scope));</code></example>
    public async Task ExecuteGroupAsync(string name, Func<Task<DatabaseMetricsGroup>> read)
    {
        DatabaseMetricsGroup group;
        try
        {
            this.Remaining();
            group = await read().ConfigureAwait(false);
            this.Remaining();
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            group = new(name, Reason: this.Reason(exception));
        }

        this.groups.Add(group with
        {
            Name = name,
            ObservedAtUtc = this.request.TimeProvider.GetUtcNow(),
            Timestamp = this.request.TimeProvider.GetTimestamp()
        });
    }

    /// <summary>Creates a command with a positive timeout and passes its precise remaining budget to the native provider.</summary>
    /// <example><code>var pages = await scope.ExecuteAsync(sql, ReadPagesAsync);</code></example>
    public async Task<T> ExecuteAsync<T>(string sql, Func<DbCommand, TimeSpan, CancellationToken, Task<T>> execute)
    {
        this.Remaining();
        await using var command = this.connection.CreateCommand();
        command.CommandText = sql;
        var remaining = this.Remaining();
        command.CommandTimeout = Seconds(remaining);
        Observer.Value?.Invoke("command", command);
        try
        {
            return await execute(command, remaining, this.deadline).ConfigureAwait(false);
        }
        finally
        {
            Observer.Value?.Invoke("complete", command);
        }
    }

    /// <summary>Maps the rows of one bounded metadata query, optionally skipping a provider settings result.</summary>
    /// <example><code>var sizes = await scope.QueryAsync(sql, row => row.GetInt64(0), configure);</code></example>
    public Task<List<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> map, Action<DbCommand, TimeSpan> configure, bool skipSettings = false)
    {
        return this.ExecuteAsync(sql, async (command, remaining, token) =>
        {
            configure(command, remaining);
            this.Remaining();
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (skipSettings)
            {
                await reader.NextResultAsync(token).ConfigureAwait(false);
            }

            var rows = new List<T>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                rows.Add(map(reader));
            }

            return rows;
        });
    }

    // Only the integration fixture observes fixed statements, scoped to its own execution context.
    internal static void Observe(Action<string, DbCommand> observer) => Observer.Value = observer;

    private static int Seconds(TimeSpan remaining) => (int)Math.Clamp(Math.Ceiling(remaining.TotalSeconds), 1, 300);

    private TimeSpan Remaining()
    {
        this.deadline.ThrowIfCancellationRequested();
        var remaining = this.request.Timeout - this.request.TimeProvider.GetElapsedTime(this.started);
        return remaining > TimeSpan.Zero ? remaining : throw new TimeoutException();
    }

    private string Reason(Exception exception)
    {
        this.cancellation.ThrowIfCancellationRequested();
        if (this.deadline.IsCancellationRequested || exception is OperationCanceledException or TimeoutException or { InnerException: TimeoutException }
            || this.request.TimeProvider.GetElapsedTime(this.started) >= this.request.Timeout)
        {
            return "timeout";
        }

        return this.classify(exception) switch
        {
            "permission-denied" => "permission-denied",
            "busy" => "busy",
            "timeout" => "timeout",
            "unsupported" => "unsupported",
            _ => "read-failed"
        };
    }
}
