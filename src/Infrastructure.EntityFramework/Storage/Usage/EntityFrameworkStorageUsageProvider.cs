// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using System.Transactions;
using Application.Storage;

/// <summary>Owns isolated contexts for optional relational usage diagnostics.</summary>
/// <example><code>var descriptor = await provider.DescribeAsync(token);</code></example>
public sealed class EntityFrameworkStorageUsageProvider<TContext>(IServiceScopeFactory scopes, StorageUsageStoreIdentity identities,
    StorageUsageFeature feature, EntityFrameworkStorageUsageOptions settings, IReadOnlyList<StorageUsageClientBinding> bindings) : IStorageUsageProvider
    where TContext : DbContext
{
    private StorageUsageProviderDescriptor resolvedDescriptor;
    private readonly string registeredDatabase = RegisterDatabase(scopes, identities, settings);

    private static string RegisterDatabase(IServiceScopeFactory scopes, StorageUsageStoreIdentity identities, EntityFrameworkStorageUsageOptions settings)
    {
        using var scope = scopes.CreateScope();
        var context = scope.ServiceProvider.GetService<TContext>();
        return context is not null && context.Database.IsRelational() ? identities.RegisterDatabase(context, settings) : null;
    }

    /// <inheritdoc />
    public async Task<Result<StorageUsageProviderDescriptor>> DescribeAsync(CancellationToken cancellationToken = default)
    {
        _ = this.registeredDatabase;
        if (Volatile.Read(ref this.resolvedDescriptor) is { } cached) return Result<StorageUsageProviderDescriptor>.Success(cached);
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetService<TContext>();
        if (context is null || !context.Database.IsRelational()) return Result<StorageUsageProviderDescriptor>.Success(new() { Feature = feature, PhysicalStoreKey = $"unsupported:{typeof(TContext).FullName}:{feature}", Bindings = bindings });
        var descriptor = identities.Describe(context, feature, StorageUsageTableMap.Create(context.Model, feature), settings);
        descriptor = descriptor with { Bindings = bindings };

        if (!descriptor.Capabilities.IsSupported) return Result<StorageUsageProviderDescriptor>.Success(descriptor);
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        var policies = (feature switch
        {
            StorageUsageFeature.Documents => scope.ServiceProvider.GetService<DocumentStorageOptions>()?.UsageCollection,
            StorageUsageFeature.Blobs => scope.ServiceProvider.GetService<BlobStorageOptions>()?.UsageCollection,
            _ => scope.ServiceProvider.GetService<FileStorageOptions>()?.UsageCollection
        }) ?? new StorageUsageCollectionOptions();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(policies.CollectionTimeout);
        var sqlServer = context.Database.ProviderName.Contains("SqlServer", StringComparison.Ordinal);
        int? previousLockTimeout = null;
        var connection = context.Database.GetDbConnection();
        try
        {
            await context.Database.OpenConnectionAsync(timeout.Token);
            await using var transaction = sqlServer ? null : await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, timeout.Token);
            if (sqlServer)
            {
                await using (var command = StorageUsageReader.Command(connection, null, "SELECT @@LOCK_TIMEOUT;", policies)) previousLockTimeout = Convert.ToInt32(await command.ExecuteScalarAsync(timeout.Token));
                await using (var command = StorageUsageReader.Command(connection, null, $"SET LOCK_TIMEOUT {Math.Max(1, (int)policies.LockTimeout.TotalMilliseconds)};", policies)) await command.ExecuteNonQueryAsync(timeout.Token);
            }
            else
            {
                await using var command = StorageUsageReader.Command(connection, transaction, $"SET TRANSACTION READ ONLY; SET LOCAL lock_timeout = '{Math.Max(1, (int)policies.LockTimeout.TotalMilliseconds)}ms';", policies);
                await command.ExecuteNonQueryAsync(timeout.Token);
            }

            var map = StorageUsageTableMap.Create(context.Model, feature);
            var resolved = new Dictionary<StorageUsageRelation, StorageUsageRelation>();
            foreach (var table in map.DataTables.Concat(map.DimensionTables).Distinct())
            {
                var sql = sqlServer
                    ? "SELECT s.name, t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE t.object_id = OBJECT_ID(CASE WHEN @schema IS NULL THEN QUOTENAME(@table) ELSE QUOTENAME(@schema) + '.' + QUOTENAME(@table) END);"
                    : "SELECT n.nspname, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = to_regclass(CASE WHEN @schema IS NULL THEN quote_ident(@table) ELSE quote_ident(@schema) || '.' || quote_ident(@table) END);";
                await using var command = StorageUsageReader.Command(connection, transaction, sql, policies);
                StorageUsageReader.Parameter(command, "@schema", table.Schema); StorageUsageReader.Parameter(command, "@table", table.Table);
                await using var reader = await command.ExecuteReaderAsync(timeout.Token);
                if (!await reader.ReadAsync(timeout.Token)) return Result<StorageUsageProviderDescriptor>.Failure("usage-table-unavailable");
                resolved[table] = new(reader.GetString(0), reader.GetString(1));
            }

            map = map with { Items = resolved[map.Items], DataTables = map.DataTables.Select(table => resolved[table]).ToArray(), DimensionTables = map.DimensionTables.Select(table => resolved[table]).ToArray() };
            descriptor = descriptor with { PhysicalStoreKey = StorageUsageStoreIdentity.ResolvedKey(descriptor.DatabaseKey, feature, map), IsPhysicalIdentityResolved = true };
            identities.ValidateResolved(context, feature, settings, descriptor, map);
            Volatile.Write(ref this.resolvedDescriptor, descriptor);
            return Result<StorageUsageProviderDescriptor>.Success(descriptor);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Result<StorageUsageProviderDescriptor>.Failure("usage-identity-timeout"); }
        catch (System.Data.Common.DbException) { return Result<StorageUsageProviderDescriptor>.Failure("usage-table-unavailable"); }
        finally
        {
            if (previousLockTimeout.HasValue)
            {
                try
                {
                    await using var restore = connection.CreateCommand();
                    restore.CommandTimeout = 1;
                    restore.CommandText = $"SET LOCK_TIMEOUT {previousLockTimeout.Value};";
                    await restore.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    if (connection is Microsoft.Data.SqlClient.SqlConnection sql) Microsoft.Data.SqlClient.SqlConnection.ClearPool(sql);
                    await connection.CloseAsync();
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<Result<StorageUsageCapture>> CaptureAsync(StorageUsageCollectionOptions options, CancellationToken cancellationToken = default)
    {
        var description = await this.DescribeAsync(cancellationToken);
        if (description.IsFailure) return description.Wrap<StorageUsageCapture>();
        var descriptor = description.Value;
        if (!descriptor.Capabilities.IsSupported) return Result<StorageUsageCapture>.Success(new() { Descriptor = descriptor, State = StorageUsageState.Unsupported, ReasonCode = "provider-unsupported" });
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        var map = StorageUsageTableMap.Create(context.Model, feature);
        var template = context.Database.GetDbConnection();
        await using var connection = System.Data.Common.DbProviderFactories.GetFactory(template).CreateConnection();
        connection.ConnectionString = template.ConnectionString;
        await connection.OpenAsync(cancellationToken);
        try
        {
            var sqlServer = context.Database.ProviderName.Contains("SqlServer", StringComparison.Ordinal);
            var fileProfile = sqlServer ? StorageUsageProviderProfile.SqlServerFiles : StorageUsageProviderProfile.PostgresFiles;
            var capture = feature == StorageUsageFeature.Files
                ? await new EntityFrameworkFileStorageUsageReader().CaptureAsync(connection, map, descriptor, options, fileProfile, sqlServer, cancellationToken)
                : sqlServer
                ? await new SqlServerStorageUsageReader().CaptureAsync(connection, map, descriptor, options, StorageUsageProviderProfile.SqlServer, cancellationToken)
                : await new PostgresStorageUsageReader().CaptureAsync(connection, map, descriptor, options, StorageUsageProviderProfile.Postgres, cancellationToken);
            identities.ValidateResolved(context, feature, settings, capture.Descriptor, map);
            return Result<StorageUsageCapture>.Success(capture with { CompletedAt = DateTimeOffset.UtcNow });
        }
        finally { await connection.CloseAsync(); }
    }
}
