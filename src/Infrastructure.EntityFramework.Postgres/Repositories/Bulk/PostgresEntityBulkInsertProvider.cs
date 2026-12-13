// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;

using System.Data;
using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

/// <summary>
/// Writes prepared entity rows through PostgreSQL binary COPY.
/// </summary>
/// <remarks>
/// This provider is registered automatically by <c>AddPostgresDbContext</c> so the shared bulk-insert dispatcher
/// selects it for Npgsql contexts. It writes through the context's existing connection and transaction.
/// </remarks>
/// <example>
/// <code>
/// var provider = new PostgresEntityBulkInsertProvider();
/// </code>
/// </example>
public sealed class PostgresEntityBulkInsertProvider : IEntityBulkInsertProvider
{
    /// <summary>
    /// The Entity Framework provider name supported by this strategy.
    /// </summary>
    public const string EntityFrameworkProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgresEntityBulkInsertProvider"/> class.
    /// </summary>
    /// <example>
    /// <code>
    /// var provider = new PostgresEntityBulkInsertProvider();
    /// </code>
    /// </example>
    public PostgresEntityBulkInsertProvider() { }

    /// <inheritdoc />
    public string ProviderName => EntityFrameworkProviderName;

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <inheritdoc />
    public string UnsupportedReason => null;

    /// <inheritdoc />
    public async Task<long> InsertAsync<TEntity>(
        DbContext context,
        EntityBulkInsertBatch<TEntity> batch,
        CancellationToken cancellationToken = default
    )
        where TEntity : class
    {
        EnsureArg.IsNotNull(context, nameof(context));
        EnsureArg.IsNotNull(batch, nameof(batch));
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Database.GetDbConnection() is not NpgsqlConnection { State: ConnectionState.Open } connection
            || context.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction transaction
            || !ReferenceEquals(transaction.Connection, connection))
        {
            throw new InvalidOperationException("PostgreSQL bulk insert requires an open Npgsql connection and its active EF transaction.");
        }

        var sql = context.GetService<ISqlGenerationHelper>();
        var table = sql.DelimitIdentifier(batch.TableName, batch.Schema);
        var columns = string.Join(", ", batch.Columns.Select(c => sql.DelimitIdentifier(c.ColumnName)));
        var copy = $"COPY {table} ({columns}) FROM STDIN (FORMAT BINARY)";
        using var command = connection.CreateCommand();
        var dataTypes = batch.Columns.Select(c =>
        {
            // Ask the normal EF parameter mapping for the wire type, including named types and aliases.
            var parameter = (NpgsqlParameter)c.Property.GetRelationalTypeMapping()
                .CreateParameter(command, c.ColumnName, null);
            return parameter.DataTypeName
                ?? throw new NotSupportedException($"PostgreSQL bulk insert cannot resolve the wire type for column '{c.ColumnName}'.");
        }).ToArray();

        var commandTimeout = batch.Options.CommandTimeout;
        string previousTimeout = null;
        if (commandTimeout > 0)
        {
            // The importer's timeout becomes available after COPY starts. Bound PostgreSQL's startup work as well.
            command.Transaction = transaction;
            command.CommandTimeout = commandTimeout;
            command.CommandText = """
                SELECT setting, set_config('statement_timeout',
                    LEAST(COALESCE(NULLIF(setting::bigint, 0), @timeout), @timeout)::text, true)
                FROM pg_settings
                WHERE name = 'statement_timeout'
                """;
            command.Parameters.AddWithValue("timeout", Math.Min((long)commandTimeout * 1000, int.MaxValue));
            previousTimeout = (string)await command.ExecuteScalarAsync(cancellationToken).AnyContext();
        }

        var inserted = 0L;
        var offset = 0;
        while (offset < batch.Entities.Count)
        {
            var count = Math.Min(batch.Options.BatchSize, batch.Entities.Count - offset);
            await using var importer = await connection.BeginBinaryImportAsync(copy, cancellationToken).AnyContext();
            importer.Timeout = TimeSpan.FromSeconds(commandTimeout);
            for (var index = offset; index < offset + count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await importer.StartRowAsync(cancellationToken).AnyContext();
                var entity = batch.Entities[index];
                for (var column = 0; column < batch.Columns.Count; column++)
                {
                    var value = batch.Columns[column].GetProviderValue(entity);
                    if (value is null)
                    {
                        await importer.WriteNullAsync(cancellationToken).AnyContext();
                    }
                    else
                    {
                        await importer.WriteAsync(value, dataTypes[column], cancellationToken).AnyContext();
                    }
                }
            }

            var completed = await importer.CompleteAsync(cancellationToken).AnyContext();
            inserted += checked((long)completed);
            offset += count;
        }

        if (previousTimeout is not null)
        {
            // Failed writes restore the transaction-local setting when the dispatcher rolls back.
            command.CommandText = "SELECT set_config('statement_timeout', @previous_timeout, true)";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("previous_timeout", previousTimeout);
            await command.ExecuteNonQueryAsync(cancellationToken).AnyContext();
        }

        return inserted;
    }
}
