// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;

using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>
/// Writes prepared entity rows through a reusable SQLite insert command.
/// </summary>
/// <remarks>
/// This provider is registered automatically by <c>AddSqliteDbContext</c> so the shared bulk-insert dispatcher
/// selects it for SQLite contexts. Each command runs in the context's existing transaction.
/// </remarks>
/// <example>
/// <code>
/// var provider = new SqliteEntityBulkInsertProvider();
/// </code>
/// </example>
public sealed class SqliteEntityBulkInsertProvider : IEntityBulkInsertProvider
{
    /// <summary>
    /// The Entity Framework provider name supported by this strategy.
    /// </summary>
    public const string EntityFrameworkProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteEntityBulkInsertProvider"/> class.
    /// </summary>
    /// <example>
    /// <code>
    /// var provider = new SqliteEntityBulkInsertProvider();
    /// </code>
    /// </example>
    public SqliteEntityBulkInsertProvider() { }

    /// <inheritdoc />
    public string ProviderName => EntityFrameworkProviderName;

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <inheritdoc />
    public string UnsupportedReason => null;

    /// <inheritdoc />
    public Task<long> InsertAsync<TEntity>(
        DbContext context,
        EntityBulkInsertBatch<TEntity> batch,
        CancellationToken cancellationToken = default
    )
        where TEntity : class
    {
        EnsureArg.IsNotNull(context, nameof(context));
        EnsureArg.IsNotNull(batch, nameof(batch));
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Database.GetDbConnection() is not SqliteConnection { State: ConnectionState.Open } connection
            || context.Database.CurrentTransaction?.GetDbTransaction() is not SqliteTransaction transaction
            || !ReferenceEquals(transaction.Connection, connection))
        {
            throw new InvalidOperationException("SQLite bulk insert requires an open SQLite connection and its active EF transaction.");
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = batch.Options.CommandTimeout;
        var sql = context.GetService<ISqlGenerationHelper>();
        var table = sql.DelimitIdentifier(batch.TableName);
        var columns = string.Join(", ", batch.Columns.Select(c => sql.DelimitIdentifier(c.ColumnName)));
        var parameters = batch.Columns.Select((c, i) => c.Property.GetRelationalTypeMapping()
            .CreateParameter(command, sql.GenerateParameterName($"p{i}"), null)).ToArray();
        command.Parameters.AddRange(parameters);
        var names = string.Join(", ", parameters.Select(p => p.ParameterName));
        command.CommandText = $"INSERT OR ABORT INTO {table} ({columns}) VALUES ({names})";
        command.Prepare();

        var inserted = 0L;
        foreach (var entity in batch.Entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var column = 0; column < batch.Columns.Count; column++)
            {
                parameters[column].Value = batch.Columns[column].GetProviderValue(entity) ?? DBNull.Value;
            }

            inserted += command.ExecuteNonQuery();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(inserted);
    }
}
