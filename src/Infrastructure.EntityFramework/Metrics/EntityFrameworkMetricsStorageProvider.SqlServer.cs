// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;

using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>Persists bounded SQL Server batches without issuing one EF command per measurement.</summary>
/// <typeparam name="TContext">The host context exposing the two annotated metric entities.</typeparam>
/// <example><code>await provider.WriteBatchAsync(batch, token);</code></example>
public sealed partial class EntityFrameworkMetricsStorageProvider<TContext>
{
    private static async Task<bool> WriteSqlServerRecordsAsync(TContext db, ICollection<MetricsRecordEntity> records, CancellationToken token)
    {
        // Small batches and other engines retain the normal EF path. Writer/resource locks are already held.
        if (records.Count < 8 || db.Database.GetDbConnection() is not SqlConnection connection
            || db.Database.CurrentTransaction?.GetDbTransaction() is not SqlTransaction transaction) return false;
        var entityType = db.Model.FindEntityType(typeof(MetricsRecordEntity));
        var table = StoreObjectIdentifier.Table(entityType.GetTableName(), entityType.GetSchema());
        var properties = entityType.GetProperties().ToArray();
        if (properties.Any(property => property.PropertyInfo is null || property.GetValueConverter() is not null)) return false;
        var sql = db.GetService<ISqlGenerationHelper>();
        var target = sql.DelimitIdentifier(table.Name, table.Schema);
        var columns = properties.Select(property => sql.DelimitIdentifier(property.GetColumnName(table))).ToArray();
        var key = sql.DelimitIdentifier(entityType.FindProperty(nameof(MetricsRecordEntity.Id)).GetColumnName(table));
        const string Staging = "[#__Metrics_Batch]";
        const string InsertColumn = "__Metrics_IsInsert";
        if (properties.Any(property => property.GetColumnName(table) == InsertColumn)) return false;
        var columnList = string.Join(", ", columns);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = db.Database.GetCommandTimeout() ?? 10;
        // TOP (0) copies only the annotated shape, without reading the retained measurement table.
        command.CommandText = $"SELECT TOP (0) {columnList}, CAST(0 AS bit) AS [{InsertColumn}] INTO {Staging} FROM {target};";
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

        using var data = new DataTable { Locale = CultureInfo.InvariantCulture };
        foreach (var property in properties)
        {
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            data.Columns.Add(property.GetColumnName(table), type.IsEnum ? Enum.GetUnderlyingType(type) : type);
        }

        data.Columns.Add(InsertColumn, typeof(bool));
        var inserts = 0;
        foreach (var record in records)
        {
            var values = properties.Select(property =>
            {
                var value = property.PropertyInfo.GetValue(record);
                return value is Enum enumeration ? Convert.ChangeType(enumeration, Enum.GetUnderlyingType(enumeration.GetType()), CultureInfo.InvariantCulture) : value ?? DBNull.Value;
            }).ToList();
            var insert = db.Entry(record).State == EntityState.Added;
            if (insert) inserts++;
            values.Add(insert);
            data.Rows.Add(values.ToArray());
        }

        using (var copy = new SqlBulkCopy(connection, SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock, transaction))
        {
            copy.DestinationTableName = Staging;
            copy.BulkCopyTimeout = command.CommandTimeout;
            foreach (DataColumn column in data.Columns) copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            await copy.WriteToServerAsync(data, token).ConfigureAwait(false);
        }

        var assignments = string.Join(", ", columns.Where(column => column != key).Select(column => $"target.{column} = source.{column}"));
        // Keep the bounded staging rows on the outer side and seek the retained table by its primary key.
        var update = inserts == records.Count ? string.Empty : $"""
            UPDATE target SET {assignments}
            FROM {Staging} AS source INNER LOOP JOIN {target} AS target ON target.{key} = source.{key}
            WHERE source.[{InsertColumn}] = 0
            OPTION (FORCE ORDER);
            """;
        var insertSql = inserts == 0 ? string.Empty : $"""
            INSERT INTO {target} ({columnList})
            SELECT {string.Join(", ", columns.Select(column => "source." + column))} FROM {Staging} AS source
            WHERE source.[{InsertColumn}] = 1;
            """;
        command.CommandText = update + insertSql + $"DROP TABLE {Staging};";
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        return true;
    }
}
