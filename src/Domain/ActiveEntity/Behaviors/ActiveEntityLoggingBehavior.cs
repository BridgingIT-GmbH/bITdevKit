// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Logs ActiveEntity operation outcomes without recording entity values, filters, or exception messages.</summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <param name="loggerFactory">The factory used to create the behavior logger.</param>
/// <example><code>configuration.For&lt;Ticket, TicketId&gt;().AddLoggingBehavior();</code></example>
public partial class ActiveEntityLoggingBehavior<TEntity>(ILoggerFactory loggerFactory)
    : ActiveEntityBehaviorBase<TEntity>, IActiveEntityOperationBehavior<TEntity>
    where TEntity : class, IEntity
{
    private readonly ILogger logger = loggerFactory?.CreateLogger<ActiveEntityLoggingBehavior<TEntity>>() ??
        NullLogger<ActiveEntityLoggingBehavior<TEntity>>.Instance;

    /// <inheritdoc />
    public Task<TResult> ExecuteAsync<TResult>(string operation, Func<Task<TResult>> next, CancellationToken cancellationToken = default) =>
        this.ExecuteAsync(operation, null, next, cancellationToken);

    /// <inheritdoc />
    public async Task<TResult> ExecuteAsync<TResult>(string operation, Type providerType, Func<Task<TResult>> next,
        CancellationToken cancellationToken = default)
    {
        var provider = providerType?.Name ?? "Unknown";
        TResult result;
        try
        {
            result = await next().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            this.Observe(operation, provider, cancelled: true);
            throw;
        }
        catch (Exception exception)
        {
            this.Observe(operation, provider, exception: exception);
            throw;
        }

        this.Observe(operation, provider, result as IResult);
        return result;
    }

    private void Observe(string operation, string provider, IResult result = null, Exception exception = null, bool cancelled = false)
    {
        try
        {
            if (cancelled)
            {
                LogCancelled(this.logger, Constants.LogKey, typeof(TEntity).Name, operation, provider);
            }
            else if (exception is not null || result is { IsFailure: true })
            {
                if (this.logger.IsEnabled(LogLevel.Warning))
                {
                    var errorTypes = exception?.GetType().Name ?? string.Join(", ", result.Errors.Select(error => error.GetType().Name).Distinct());
                    LogFailure(this.logger, Constants.LogKey, typeof(TEntity).Name, operation, provider, errorTypes);
                }
            }
            else
            {
                LogSuccess(this.logger, Constants.LogKey, typeof(TEntity).Name, operation, provider);
            }
        }
        catch (Exception)
        {
            // Observation must preserve the outcome of an operation that may already have committed.
        }
    }

    [LoggerMessage(20, LogLevel.Debug, "[{LogKey}] ActiveEntity {Operation} succeeded (entityType={EntityType}, provider={Provider})")]
    private static partial void LogSuccess(ILogger logger, string logKey, string entityType, string operation, string provider);

    [LoggerMessage(21, LogLevel.Warning, "[{LogKey}] ActiveEntity {Operation} failed (entityType={EntityType}, provider={Provider}, errorTypes={ErrorTypes})")]
    private static partial void LogFailure(ILogger logger, string logKey, string entityType, string operation, string provider, string errorTypes);

    [LoggerMessage(22, LogLevel.Debug, "[{LogKey}] ActiveEntity {Operation} cancelled (entityType={EntityType}, provider={Provider})")]
    private static partial void LogCancelled(ILogger logger, string logKey, string entityType, string operation, string provider);
}
