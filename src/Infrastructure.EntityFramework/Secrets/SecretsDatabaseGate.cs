// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Diagnostics;

/// <summary>Checks the host's readiness signal before any Secrets operation can resolve its context.</summary>
/// <example><code>if (!gate.TryEnter()) return;</code></example>
public sealed class SecretsDatabaseGate<TDbContext>(
    IDatabaseReadyService readiness = null,
    ILogger<SecretsDatabaseGate<TDbContext>> logger = null,
    TimeProvider timeProvider = null,
    bool hasSeeds = false)
    where TDbContext : DbContext, ISecretsContext
{
    private static readonly string DatabaseName = typeof(TDbContext).Name;
    private readonly ConditionalWeakTable<DbContext, object> active = new();
    private volatile bool seeding = hasSeeds;

    /// <summary>Checks the named database and seed pass immediately, including on a cache hit.</summary>
    /// <example><code>var available = gate.TryEnter();</code></example>
    public bool TryEnter() => !this.seeding && this.CanInitialize();

    /// <summary>Waits off the startup path for the host to make this database available.</summary>
    /// <example><code>await gate.WaitAsync(stoppingToken);</code></example>
    public async Task WaitAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (!this.CanInitialize())
        {
            try
            {
                await readiness.WaitForReadyAsync(DatabaseName, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (this.CanInitialize())
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
                logger?.LogError("[{LogKey}] database readiness wait failed (context={Context}, reason={Reason})",
                    "Secrets", DatabaseName, ex is TimeoutException ? "timeout" : "fault");
            }

            // A fault can persist across many attempts. Never spin or assume a timeout grants access.
            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider ?? TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
    }

    internal bool CanInitialize() => readiness is null ||
        (readiness.IsReady(DatabaseName) && !readiness.IsFaulted(DatabaseName));

    internal void CompleteSeeding() => this.seeding = false;

    internal void Configure(DbContextOptionsBuilder options)
    {
        if (readiness is not null)
        {
            options.AddInterceptors(new Guard(this));
        }
    }

    internal async Task<Result<T>> ExecuteAsync<T>(TDbContext context, Func<TDbContext, Task<Result<T>>> operation)
    {
        if (readiness is null)
        {
            return await operation(context).ConfigureAwait(false);
        }

        // The application also uses this context for migrations. Guard only the instance in the Secrets scope.
        this.active.Add(context, this);
        try
        {
            return await operation(context).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception.GetBaseException() is ReadinessLostException)
        {
            return SecretFailure.Of<T>("SecretsNotReady");
        }
        finally
        {
            this.active.Remove(context);
        }
    }

    private sealed class ReadinessLostException : InvalidOperationException;

    private sealed class Guard(SecretsDatabaseGate<TDbContext> gate) : DbCommandInterceptor, IDbConnectionInterceptor
    {
        private void Check(DbContext context)
        {
            if (context != null && gate.active.TryGetValue(context, out _) && !gate.CanInitialize())
            {
                throw new ReadinessLostException();
            }
        }

        InterceptionResult IDbConnectionInterceptor.ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            this.Check(eventData.Context);
            return result;
        }

        ValueTask<InterceptionResult> IDbConnectionInterceptor.ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken)
        {
            this.Check(eventData.Context);
            return ValueTask.FromResult(result);
        }

        Task IDbConnectionInterceptor.ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken)
        {
            this.Check(eventData.Context);
            return Task.CompletedTask;
        }

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result)
        {
            this.Check(eventData.Context);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            this.Check(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            this.Check(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            this.Check(eventData.Context);
            return ValueTask.FromResult(result);
        }
    }
}
