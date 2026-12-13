// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;

using System.Data;
using System.Transactions;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Executes exactly one provider-native entity bulk insert operation.
/// </summary>
/// <typeparam name="TEntity">The entity type to insert.</typeparam>
/// <typeparam name="TContext">The Entity Framework context that owns the entity mapping and transaction.</typeparam>
/// <example>
/// <code>
/// var inserter = serviceProvider.GetRequiredService&lt;IEntityBulkInserter&lt;Person&gt;&gt;();
/// var result = await inserter.InsertAsync(people, cancellationToken);
/// </code>
/// </example>
public sealed partial class EntityFrameworkEntityBulkInserter<TEntity, TContext>
    : IEntityBulkInserter<TEntity>
    where TEntity : class, IEntity
    where TContext : DbContext
{
    private readonly ILogger<EntityFrameworkEntityBulkInserter<TEntity, TContext>> logger;
    private readonly TContext context;
    private readonly EntityBulkInsertMappingBuilder<TEntity> mappingBuilder;
    private readonly EntityBulkInsertOptions options;
    private readonly IReadOnlyList<IEntityBulkInsertProvider> providers;

    internal EntityFrameworkEntityBulkInserter(
        ILoggerFactory loggerFactory,
        TContext context,
        EntityBulkInsertMappingBuilder<TEntity> mappingBuilder,
        EntityBulkInsertOptions options,
        IEnumerable<IEntityBulkInsertProvider> providers)
    {
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        this.mappingBuilder = mappingBuilder ?? throw new ArgumentNullException(nameof(mappingBuilder));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.providers = (providers ?? []).Where(provider => provider is not null).ToArray();
        this.logger = loggerFactory?.CreateLogger<EntityFrameworkEntityBulkInserter<TEntity, TContext>>() ??
            NullLoggerFactory.Instance.CreateLogger<EntityFrameworkEntityBulkInserter<TEntity, TContext>>();
    }

    /// <inheritdoc />
    public async Task<Result<long>> InsertAsync(
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var items = Materialize(entities);
        if (items.Count == 0)
        {
            return Result<long>.Success(0);
        }

        var providerName = this.context.Database.ProviderName ?? string.Empty;
        var providerResult = this.SelectProvider(providerName);
        if (providerResult.IsFailure)
        {
            return Failure(providerResult.Messages, providerResult.Errors);
        }

        var provider = providerResult.Value;
        if (!provider.IsSupported)
        {
            return Result<long>.Failure().WithError(new EntityBulkInsertPreconditionError(
                "provider.support",
                string.IsNullOrWhiteSpace(provider.UnsupportedReason)
                    ? $"Entity bulk insert is not supported by provider '{GetDisplayProviderName(providerName)}'."
                    : provider.UnsupportedReason));
        }

        var precondition = this.ValidatePreconditions(providerName);
        if (precondition is not null)
        {
            return Result<long>.Failure().WithError(precondition);
        }

        EntityBulkInsertBatch<TEntity> batch;
        try
        {
            this.options.Validate();
            var analysis = this.mappingBuilder.Analyze(this.context, items, this.options);
            batch = this.mappingBuilder.Build(analysis);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result<long>.Failure().WithError(new EntityBulkInsertPreconditionError(
                "mapping",
                exception.Message));
        }

        return await this.ExecuteNativeAsync(provider, providerName, batch, cancellationToken).AnyContext();
    }

    private async Task<Result<long>> ExecuteNativeAsync(
        IEntityBulkInsertProvider provider,
        string providerName,
        EntityBulkInsertBatch<TEntity> batch,
        CancellationToken cancellationToken)
    {
        var callerTransaction = this.context.Database.CurrentTransaction;
        var openedConnection = callerTransaction is null && this.context.Database.IsRelational() &&
            this.context.Database.GetDbConnection().State is not ConnectionState.Open;
        IDbContextTransaction ownedTransaction = null;
        string savepoint = null;
        var stage = "connection";

        try
        {
            if (openedConnection)
            {
                await this.context.Database.OpenConnectionAsync(cancellationToken).AnyContext();
            }

            if (callerTransaction is null)
            {
                stage = "transaction.begin";
                ownedTransaction = await this.context.Database.BeginTransactionAsync(cancellationToken).AnyContext();
            }
            else if (!this.HasBulkInsertRecovery(callerTransaction))
            {
                stage = "transaction.savepoint";
                var name = $"bulk_{Guid.NewGuid():N}"[..32];
                await callerTransaction.CreateSavepointAsync(name, cancellationToken).AnyContext();
                savepoint = name;
            }

            stage = "provider";
            TypedLogger.LogBulkInsert(
                this.logger,
                Infrastructure.EntityFramework.Constants.LogKey,
                typeof(TEntity).Name,
                batch.Entities.Count,
                providerName,
                provider.GetType().Name);
            var inserted = await provider.InsertAsync(this.context, batch, cancellationToken).AnyContext();

            cancellationToken.ThrowIfCancellationRequested();
            if (ownedTransaction is not null)
            {
                stage = "transaction.commit";
                await ownedTransaction.CommitAsync(cancellationToken).AnyContext();
            }
            else if (savepoint is not null)
            {
                stage = "transaction.savepoint.release";
                await callerTransaction.ReleaseSavepointAsync(savepoint, CancellationToken.None).AnyContext();
            }

            return Result<long>.Success(inserted);
        }
        catch (OperationCanceledException exception)
        {
            if (await RollbackAsync().AnyContext() is { } rollbackError)
            {
                exception.Data[nameof(InsertAsync)] = rollbackError;
            }

            throw;
        }
        catch (Exception exception)
        {
            var result = Result<long>.Failure(new EntityBulkInsertProviderError(stage, providerName, exception.Message, exception));
            var rollbackError = await RollbackAsync().AnyContext();
            return rollbackError is null ? result : result.WithError(rollbackError);
        }
        finally
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.DisposeAsync().AnyContext();
            }

            if (openedConnection)
            {
                await this.context.Database.CloseConnectionAsync().AnyContext();
            }
        }

        async Task<IResultError> RollbackAsync()
        {
            try
            {
                if (ownedTransaction is not null)
                {
                    await ownedTransaction.RollbackAsync(CancellationToken.None).AnyContext();
                }
                else if (savepoint is not null)
                {
                    await callerTransaction.RollbackToSavepointAsync(savepoint, CancellationToken.None).AnyContext();
                    await callerTransaction.ReleaseSavepointAsync(savepoint, CancellationToken.None).AnyContext();
                }

                return null;
            }
            catch (Exception exception)
            {
                return new EntityBulkInsertProviderError("transaction.rollback", providerName,
                    "Could not roll back bulk insert changes. Roll back any caller-owned transaction.", exception);
            }
        }
    }

    private EntityBulkInsertPreconditionError ValidatePreconditions(string providerName)
    {
        if (EntityFrameworkActiveEntityTransaction.HasLifecycleWrite(this.context))
        {
            return new EntityBulkInsertPreconditionError(
                "context",
                "An EF ActiveEntity lifecycle callback cannot run a bulk insert on its write context.");
        }

        if (Transaction.Current is not null || this.context.Database.GetEnlistedTransaction() is not null)
        {
            return new EntityBulkInsertPreconditionError(
                "transaction.ambient",
                "Native entity bulk insert requires a transaction owned or supplied through EF Core.");
        }

        var callerTransaction = this.context.Database.CurrentTransaction;
        if (callerTransaction is { SupportsSavepoints: false } && !this.HasBulkInsertRecovery(callerTransaction))
        {
            return new EntityBulkInsertPreconditionError(
                "transaction.savepoint",
                "Native entity bulk insert requires savepoint support in a caller-owned EF transaction.");
        }

        if (callerTransaction is null && this.context.Database.CreateExecutionStrategy().RetriesOnFailure)
        {
            return new EntityBulkInsertPreconditionError(
                "transaction.retry-strategy",
                $"Native entity bulk insert for provider '{GetDisplayProviderName(providerName)}' cannot own a transaction while the EF execution strategy retries. Run inside a caller-owned retry scope and EF transaction.");
        }

        return null;
    }

    private bool HasBulkInsertRecovery(IDbContextTransaction transaction) =>
        EntityFrameworkActiveEntityTransaction.Current(this.context)?.CoversBulkInsert(transaction) == true;

    private static IReadOnlyList<TEntity> Materialize(IEnumerable<TEntity> entities)
    {
        if (entities is IReadOnlyList<TEntity> items && items.All(entity => entity is not null))
        {
            return items;
        }

        return (entities ?? []).Where(entity => entity is not null).ToArray();
    }

    private Result<IEntityBulkInsertProvider> SelectProvider(string providerName)
    {
        try
        {
            return Result<IEntityBulkInsertProvider>.Success(this.GetProvider(providerName));
        }
        catch (Exception exception)
        {
            return Result<IEntityBulkInsertProvider>.Failure().WithError(
                new EntityBulkInsertProviderError("provider-selection", providerName, exception.Message, exception));
        }
    }

    private IEntityBulkInsertProvider GetProvider(string providerName)
    {
        var matches = this.providers.Where(provider =>
            string.Equals(provider.ProviderName, providerName, StringComparison.Ordinal)).ToArray();

        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new NotSupportedException(
                $"Bulk insert for '{typeof(TEntity).Name}' does not have a registered provider for '{GetDisplayProviderName(providerName)}'. Registered providers: {GetRegisteredProviderNames(this.providers)}."),
            _ => throw new InvalidOperationException(
                $"Bulk insert for '{typeof(TEntity).Name}' has multiple registered providers for '{GetDisplayProviderName(providerName)}': {string.Join(", ", matches.Select(provider => provider.GetType().FullName))}."),
        };
    }

    private static Result<long> Failure(IEnumerable<string> messages, IEnumerable<IResultError> errors) =>
        Result<long>.Failure().WithMessages(messages ?? []).WithErrors(errors ?? []);

    private static string GetDisplayProviderName(string providerName) =>
        string.IsNullOrWhiteSpace(providerName) ? "<unknown>" : providerName;

    private static string GetRegisteredProviderNames(IEnumerable<IEntityBulkInsertProvider> providers)
    {
        var names = providers.Select(provider => provider.ProviderName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        return names.Length == 0 ? "<none>" : string.Join(", ", names);
    }

    private static partial class TypedLogger
    {
        [LoggerMessage(1, LogLevel.Debug, "[{LogKey}] bulk inserting {EntityCount} {EntityType} entities with {EntityFrameworkProvider} using {BulkInsertProvider}")]
        public static partial void LogBulkInsert(
            ILogger logger,
            string logKey,
            string entityType,
            int entityCount,
            string entityFrameworkProvider,
            string bulkInsertProvider);
    }
}
