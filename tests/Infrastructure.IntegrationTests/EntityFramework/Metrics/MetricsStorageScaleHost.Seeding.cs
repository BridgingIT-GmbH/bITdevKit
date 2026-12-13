// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using System.Data;
using System.Globalization;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

/// <summary>Builds real qualification datasets using bounded native fixture inserts.</summary>
/// <example><code>await host.SeedAsync(records, token);</code></example>
public sealed partial class MetricsStorageScaleHost
{
    /// <summary>Defers secondary index maintenance during fixture construction and restores the annotated indexes before probes.</summary>
    /// <remarks>Only the disposable test dataset uses this DDL. Production operations always run with every index present.</remarks>
    /// <example><code>await host.ConfigureFixtureIndexesAsync(true, token);</code></example>
    public async Task ConfigureFixtureIndexesAsync(bool ready, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Metrics {this.target}: {(ready ? "building" : "deferring")} fixture secondary indexes.");
        if (this.target == "litedb")
        {
            var database = new LiteDbFeatureDatabase(this.services.GetRequiredService<IServiceScopeFactory>(), this.nativeOptions);
            await database.ExecuteNativeAsync(db =>
            {
                var rows = db.GetCollection<global::LiteDB.BsonDocument>(this.nativeOptions.CollectionPrefix + "_records");
                foreach (var name in new[] { "HistoryIndex", "SourceIndex", "ExpiryIndex", "GenerationIndex", "NodeCheckpointIndex", "RunCheckpointIndex", "ResourceCheckpointIndex", "OwnershipCheckpointIndex" })
                {
                    if (ready) rows.EnsureIndex(name, "$." + name);
                    else rows.DropIndex(name);
                }

                return true;
            }, cancellationToken);
            return;
        }

        await using var scope = this.services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsDbContext>();
        db.Database.SetCommandTimeout(600);
        var model = db.GetService<IDesignTimeModel>().Model;
        var entity = model.FindEntityType(typeof(MetricsRecordEntity));
        var table = StoreObjectIdentifier.Table(entity.GetTableName(), entity.GetSchema());
        var sql = db.GetService<ISqlGenerationHelper>();
        foreach (var index in entity.GetIndexes())
        {
            if (!ready)
            {
                var drop = "DROP INDEX " + sql.DelimitIdentifier(index.GetDatabaseName(), this.target == "postgres" ? entity.GetSchema() : null);
                if (this.target == "sqlserver") drop += " ON " + sql.DelimitIdentifier(entity.GetTableName(), entity.GetSchema());
                await db.Database.ExecuteSqlRawAsync(drop, cancellationToken);
                continue;
            }

            var create = new CreateIndexOperation
            {
                Name = index.GetDatabaseName(), Table = entity.GetTableName(), Schema = entity.GetSchema(),
                Columns = index.Properties.Select(property => property.GetColumnName(table)).ToArray(),
                IsUnique = index.IsUnique, IsDescending = index.IsDescending?.ToArray()
            };

            foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate([create], model))
            {
                await db.Database.ExecuteSqlRawAsync(command.CommandText, cancellationToken);
            }
        }

        if (ready && this.target == "postgres")
        {
            // COPY and index creation finish before autovacuum's normal analyze cadence.
            // Qualify normal cost-based plans with statistics describing the real fixture, without forcing an index.
            var analyze = "ANALYZE " + sql.DelimitIdentifier(entity.GetTableName(), entity.GetSchema());
            await db.Database.ExecuteSqlRawAsync(analyze, cancellationToken);
        }
    }

    private static readonly string[] RecordColumns =
    [
        "OwnershipKind", "OwnerKey", "NodeId", "NodeKey", "RunId", "ResourceId", "CollectedByNodeId", "CollectedByRunId", "ResourceLeaseToken", "ResourceLeaseFence", "CollectionVersion", "CollectionRequestId", "Id", "Generation", "Kind", "SourceKey", "StreamKey", "Feature", "MetricName", "PhysicalSourceKey", "ClientKey", "ScopeKind", "ScopeKey", "ObservedAt", "ExpiresAt", "WriterRunId", "CaptureSequence", "PayloadVersion", "PayloadBytes", "PayloadJson"
    ];

    private static readonly Type[] RecordTypes =
    [
        typeof(int), typeof(string), typeof(string), typeof(string), typeof(Guid), typeof(string), typeof(string), typeof(Guid), typeof(Guid), typeof(long), typeof(long), typeof(Guid), typeof(string), typeof(long), typeof(int), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(int), typeof(string), typeof(long), typeof(long), typeof(Guid), typeof(long), typeof(int), typeof(int), typeof(string)
    ];

    private static readonly NpgsqlDbType[] PostgresTypes =
    [
        NpgsqlDbType.Integer, NpgsqlDbType.Text, NpgsqlDbType.Text, NpgsqlDbType.Text, NpgsqlDbType.Uuid, NpgsqlDbType.Text, NpgsqlDbType.Text, NpgsqlDbType.Uuid, NpgsqlDbType.Uuid, NpgsqlDbType.Bigint, NpgsqlDbType.Bigint, NpgsqlDbType.Uuid, NpgsqlDbType.Text, NpgsqlDbType.Bigint, NpgsqlDbType.Integer, NpgsqlDbType.Text, NpgsqlDbType.Text, NpgsqlDbType.Text, NpgsqlDbType.Text, NpgsqlDbType.Text, NpgsqlDbType.Text, NpgsqlDbType.Integer, NpgsqlDbType.Text, NpgsqlDbType.Bigint, NpgsqlDbType.Bigint, NpgsqlDbType.Uuid, NpgsqlDbType.Bigint, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Text
    ];

    /// <summary>Seeds at most one production-sized batch without using EF tracking to construct the fixture.</summary>
    /// <remarks>Qualification reads, writes, retries, clearing, and sweeping still use the real provider.</remarks>
    /// <example><code>await host.SeedAsync(batch, cancellationToken);</code></example>
    public async Task SeedAsync(IReadOnlyList<MetricsStorageRecord> records, CancellationToken cancellationToken)
    {
        records.Count.ShouldBeLessThanOrEqualTo(512);
        records.Sum(record => record.AccountedBytes).ShouldBeLessThanOrEqualTo(4194304L);
        if (this.target == "litedb")
        {
            var database = new LiteDbFeatureDatabase(this.services.GetRequiredService<IServiceScopeFactory>(), this.nativeOptions);
            var inserted = await database.ExecuteNativeAsync(db => db.GetCollection<global::LiteDB.BsonDocument>(this.nativeOptions.CollectionPrefix + "_records")
                .InsertBulk(records.Select(NativeSeedRow), 512), cancellationToken);
            inserted.ShouldBe(records.Count);
            return;
        }

        await using var scope = this.services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken);
        var entity = db.Model.FindEntityType(typeof(MetricsRecordEntity));
        var sql = db.GetService<ISqlGenerationHelper>();
        var table = sql.DelimitIdentifier(entity.GetTableName(), entity.GetSchema());
        var columns = string.Join(", ", RecordColumns.Select(sql.DelimitIdentifier));
        var connection = db.Database.GetDbConnection();
        if (connection is SqlConnection server)
        {
            using var data = new DataTable();
            for (var index = 0; index < RecordColumns.Length; index++) data.Columns.Add(RecordColumns[index], RecordTypes[index]);
            foreach (var record in records) data.Rows.Add(Values(record));
            using var copy = new SqlBulkCopy(server, SqlBulkCopyOptions.UseInternalTransaction | SqlBulkCopyOptions.TableLock, null)
            {
                DestinationTableName = table,
                BatchSize = 512,
                BulkCopyTimeout = 60
            };

            foreach (var name in RecordColumns) copy.ColumnMappings.Add(name, name);
            await copy.WriteToServerAsync(data, cancellationToken);
            return;
        }

        if (connection is NpgsqlConnection postgres)
        {
            await using var copy = await postgres.BeginBinaryImportAsync($"COPY {table} ({columns}) FROM STDIN (FORMAT BINARY)", cancellationToken);
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                copy.StartRow();
                var values = Values(record);
                for (var index = 0; index < values.Length; index++)
                {
                    if (values[index] is DBNull) copy.WriteNull();
                    else copy.Write(values[index], PostgresTypes[index]);
                }
            }

            (await copy.CompleteAsync(cancellationToken)).ShouldBe((ulong)records.Count);
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var parameters = Enumerable.Range(0, RecordColumns.Length).Select(index => "@p" + index).ToArray();
        command.CommandText = $"INSERT INTO {table} ({columns}) VALUES ({string.Join(", ", parameters)})";
        foreach (var name in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            command.Parameters.Add(parameter);
        }

        foreach (var record in records)
        {
            var values = Values(record);
            for (var index = 0; index < values.Length; index++) command.Parameters[index].Value = values[index];
            (await command.ExecuteNonQueryAsync(cancellationToken)).ShouldBe(1);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // The test-only native fixture follows the version-2 owner-aware scalar envelope.
    private static string Generation(long generation) => ((ulong)generation).ToString("x16", CultureInfo.InvariantCulture);
    private static string Ordered(long value) => (unchecked((ulong)value) ^ 0x8000000000000000UL).ToString("x16", CultureInfo.InvariantCulture);
    private static string ReverseTime(long value) => (~(unchecked((ulong)value) ^ 0x8000000000000000UL)).ToString("x16", CultureInfo.InvariantCulture);
    private static string ReverseId(string id) => string.Create(id.Length, id, static (span, value) => { for (var index = 0; index < span.Length; index++) span[index] = "fedcba9876543210"["0123456789abcdef".IndexOf(value[index])]; });

    private static global::LiteDB.BsonDocument NativeSeedRow(MetricsStorageRecord record) => new()
    {
        ["OwnershipKind"] = (int)record.OwnershipKind,
        ["OwnerKey"] = record.OwnerKey,
        ["NodeId"] = record.NodeId,
        ["NodeKey"] = record.NodeKey,
        ["RunId"] = record.RunId.ToString("N"),
        ["ResourceId"] = record.ResourceId,
        ["CollectedByNodeId"] = record.CollectedByNodeId,
        ["CollectedByRunId"] = record.CollectedByRunId.ToString("N"),
        ["ResourceLeaseToken"] = record.ResourceLeaseToken.ToString("N"),
        ["ResourceLeaseFence"] = record.ResourceLeaseFence,
        ["CollectionVersion"] = record.CollectionVersion,
        ["CollectionRequestId"] = record.CollectionRequestId is { } valueCollectionRequestId ? new global::LiteDB.BsonValue(valueCollectionRequestId.ToString("N")) : global::LiteDB.BsonValue.Null,
        ["_id"] = record.Id,
        ["Id"] = record.Id,
        ["Generation"] = record.Generation,
        ["Kind"] = (int)record.Kind,
        ["SourceKey"] = record.SourceKey,
        ["StreamKey"] = record.StreamKey,
        ["Feature"] = record.Feature,
        ["MetricName"] = record.MetricName,
        ["PhysicalSourceKey"] = record.PhysicalSourceKey,
        ["ClientKey"] = record.ClientKey,
        ["ScopeKind"] = (int)record.ScopeKind,
        ["ScopeKey"] = record.ScopeKey,
        ["ObservedAt"] = record.ObservedAt,
        ["ExpiresAt"] = record.ExpiresAt,
        ["WriterRunId"] = record.WriterRunId.ToString("N"),
        ["CaptureSequence"] = record.CaptureSequence,
        ["PayloadVersion"] = record.PayloadVersion,
        ["PayloadBytes"] = record.PayloadBytes,
        ["PayloadJson"] = record.PayloadJson,
        ["NodeCheckpointIndex"] = record.Kind == MetricsStorageRecordKind.Checkpoint && record.OwnershipKind == MetricsOwnershipKind.NodeRun ? CheckpointPrefix(record) + record.NodeKey + record.StreamKey + record.Id : string.Empty,
        ["RunCheckpointIndex"] = record.Kind == MetricsStorageRecordKind.Checkpoint && record.OwnershipKind == MetricsOwnershipKind.NodeRun ? CheckpointPrefix(record) + record.RunId.ToString("N") + record.StreamKey + record.Id : string.Empty,
        ["ResourceCheckpointIndex"] = record.Kind == MetricsStorageRecordKind.Checkpoint && record.OwnershipKind == MetricsOwnershipKind.SharedResource ? CheckpointPrefix(record) + record.ResourceId + record.StreamKey + record.Id : string.Empty,
        ["OwnershipCheckpointIndex"] = record.Kind == MetricsStorageRecordKind.Checkpoint ? CheckpointPrefix(record) + ((int)record.OwnershipKind).ToString("x2", CultureInfo.InvariantCulture) + record.StreamKey + record.Id : string.Empty,
        ["HistoryIndex"] = Generation(record.Generation) + ((int)record.Kind).ToString("x2", CultureInfo.InvariantCulture) + record.StreamKey + ReverseTime(record.ObservedAt) + ReverseId(record.Id),
        ["SourceIndex"] = Generation(record.Generation) + ((int)record.Kind).ToString("x2", CultureInfo.InvariantCulture) + MetricsStorageIdentity.Hash(record.SourceKey) + record.StreamKey + record.Id,
        ["ExpiryIndex"] = Ordered(record.ExpiresAt) + record.Id,
        ["GenerationIndex"] = Generation(record.Generation) + record.Id
    };

    private static string CheckpointPrefix(MetricsStorageRecord record) => Generation(record.Generation) + "01" + MetricsStorageIdentity.Hash(record.SourceKey);

    private static object[] Values(MetricsStorageRecord record) =>
    [
        (int)record.OwnershipKind, record.OwnerKey, record.NodeId, record.NodeKey, record.RunId, record.ResourceId, record.CollectedByNodeId, record.CollectedByRunId, record.ResourceLeaseToken, record.ResourceLeaseFence, record.CollectionVersion, record.CollectionRequestId is { } collectionRequestId ? collectionRequestId : DBNull.Value, record.Id, record.Generation, (int)record.Kind, record.SourceKey, record.StreamKey, record.Feature, record.MetricName, record.PhysicalSourceKey, record.ClientKey, (int)record.ScopeKind, record.ScopeKey, record.ObservedAt, record.ExpiresAt, record.WriterRunId, record.CaptureSequence, record.PayloadVersion, record.PayloadBytes, record.PayloadJson
    ];
}
