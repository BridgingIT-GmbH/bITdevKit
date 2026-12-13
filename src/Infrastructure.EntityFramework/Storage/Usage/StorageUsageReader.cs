// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using System.Data.Common;
using System.Globalization;
using System.Text;
using Application.Storage;

/// <summary>Provides bounded command execution and sample validation for engine readers.</summary>
/// <example><code>var percent = StorageUsageReader.SamplePercent(10000, options);</code></example>
public static class StorageUsageReader
{
    /// <summary>Derives a page-targeted percentage without requesting a complete traversal.</summary>
    /// <example><code>var percent = StorageUsageReader.SamplePercent(10000, options);</code></example>
    public static double SamplePercent(long pages, StorageUsageCollectionOptions options) => pages <= 0 ? 0 : Math.Min(options.MaxSamplePercent, 100d * options.TargetSamplePages / pages);

    /// <summary>Reads one complete narrow sample and rejects row or byte overflow.</summary>
    /// <example><code>var sample = await StorageUsageReader.SampleAsync(connection, transaction, sql, options, token);</code></example>
    public static async Task<(IReadOnlyList<StorageUsageSample> Rows, bool Complete)> SampleAsync(DbConnection connection, DbTransaction transaction, string sql, StorageUsageCollectionOptions options, CancellationToken token)
    {
        await using var command = Command(connection, transaction, sql, options);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<StorageUsageSample>();
        long bytes = 0;
        while (await reader.ReadAsync(token))
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2)) return ([], false);
            var scope = reader.GetString(0);
            var original = reader.GetInt64(1);
            var stored = reader.GetInt64(2);
            bytes += Encoding.UTF8.GetByteCount(scope) + 16L;
            if (rows.Count >= options.MaxSampleRows || bytes > options.MaxSampleMetadataBytes || original < 0 || stored < 0 || string.IsNullOrEmpty(scope)) return ([], false);
            rows.Add(new() { Scope = scope, OriginalBytes = original, StoredBytes = stored });
        }

        return (Array.AsReadOnly(rows.ToArray()), true);
    }

    /// <summary>Creates a command on a diagnostics-owned connection.</summary>
    /// <example><code>await using var command = StorageUsageReader.Command(connection, transaction, sql, options);</code></example>
    public static DbCommand Command(DbConnection connection, DbTransaction transaction, string sql, StorageUsageCollectionOptions options)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = Math.Max(1, (int)Math.Ceiling(options.CollectionTimeout.TotalSeconds));
        return command;
    }

    /// <summary>Adds a value parameter; identifiers must come from the trusted EF model.</summary>
    /// <example><code>StorageUsageReader.Parameter(command, "@table", table.Table);</code></example>
    public static void Parameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        if (value is null or string) parameter.DbType = System.Data.DbType.String;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    /// <summary>Formats a finite sampling percentage independently of application culture.</summary>
    /// <example><code>var sqlNumber = StorageUsageReader.Number(percent);</code></example>
    public static string Number(double value) => value.ToString("0.###############", CultureInfo.InvariantCulture);
}
