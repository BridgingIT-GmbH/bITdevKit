// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using System.Security.Cryptography;
using System.Text;
using Application.Storage;

/// <summary>Creates opaque database and feature identities and rejects conflicting overrides.</summary>
/// <example><code>var descriptor = identities.Describe(context, feature, map, options);</code></example>
public sealed class StorageUsageStoreIdentity
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IServiceProvider, StorageUsageStoreIdentity> StandaloneIdentities = new();

    /// <summary>Shares identities for deferred file registrations, including hosts without document or blob adapters.</summary>
    /// <example><code>var identity = StorageUsageStoreIdentity.For(services);</code></example>
    public static StorageUsageStoreIdentity For(IServiceProvider services) => services.GetService<StorageUsageStoreIdentity>() ?? StandaloneIdentities.GetValue(services, _ => new());

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> databases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> overrides = new(StringComparer.Ordinal);

    /// <summary>Builds stable keys without retaining credentials or exporting endpoints.</summary>
    /// <example><code>var descriptor = identities.Describe(context, feature, map, options);</code></example>
    public StorageUsageProviderDescriptor Describe(DbContext context, StorageUsageFeature feature, StorageUsageTableMap map, EntityFrameworkStorageUsageOptions options)
    {
        var engine = context.Database.ProviderName ?? "unknown";
        var connection = context.Database.GetDbConnection();
        var database = connection.Database;
        var layout = Layout(map);
        var connectionSettings = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connection.ConnectionString };
        var namespaceIdentity = map.DataTables.Concat(map.DimensionTables).Any(table => table.Schema is null)
            ? string.Join("|", connectionSettings.Keys.Cast<string>().Where(key => key.Equals("Search Path", StringComparison.OrdinalIgnoreCase) || key.Equals("Username", StringComparison.OrdinalIgnoreCase) || key.Equals("User ID", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).Select(key => connectionSettings[key]?.ToString())) : string.Empty;
        if (options.PhysicalStoreId is not null)
        {
            lock (this.overrides)
            {
                var key = $"{engine}|{options.PhysicalStoreId}|{feature}";
                var signature = $"{database}|{layout}";
                if (this.overrides.TryGetValue(key, out var existing) && existing != signature) throw new InvalidOperationException("Usage identity override has conflicting database or table mappings.");
                this.overrides[key] = signature;
            }
        }

        var databaseKey = this.RegisterDatabase(context, options);
        return new() { Feature = feature, DatabaseKey = databaseKey, PhysicalStoreKey = Hash($"{databaseKey}|{feature}|{layout}|{namespaceIdentity}"), Capabilities = StorageUsageProviderProfile.CapabilitiesFor(engine, feature) };
    }

    /// <summary>Registers connection aliases before workers start, sharing overrides across all relational storage features.</summary>
    /// <example><code>var key = identities.RegisterDatabase(context, options);</code></example>
    public string RegisterDatabase(DbContext context, EntityFrameworkStorageUsageOptions options)
    {
        var connection = context.Database.GetDbConnection();
        var engine = context.Database.ProviderName;
        var actual = Hash($"{engine}|{connection.DataSource.Trim().ToLowerInvariant()}|{connection.Database}");
        if (options.PhysicalStoreId is null) return this.databases.GetValueOrDefault(actual) ?? actual;
        var canonical = Hash($"{engine}|override:{options.PhysicalStoreId}");
        lock (this.overrides)
        {
            var key = "database:" + canonical;
            if (this.overrides.TryGetValue(key, out var previous) && previous != connection.Database) throw new InvalidOperationException("Usage identity override merges conflicting database names.");
            this.overrides[key] = connection.Database;
        }

        if (this.databases.GetOrAdd(actual, canonical) != canonical) throw new InvalidOperationException("Usage aliases specify conflicting database identity overrides.");
        return canonical;
    }

    /// <summary>Rejects incompatible resolved table sets or scalar mappings for an explicit common store.</summary>
    /// <example><code>identities.ValidateResolved(context, feature, options, descriptor, map);</code></example>
    public void ValidateResolved(DbContext context, StorageUsageFeature feature, EntityFrameworkStorageUsageOptions options, Application.Storage.StorageUsageProviderDescriptor descriptor, StorageUsageTableMap map)
    {
        if (!descriptor.IsPhysicalIdentityResolved) return;
        lock (this.overrides)
        {
            var columns = $"{map.ScopeColumn}|{map.OriginalColumn}|{map.StoredColumn}|{map.DirectoryScopeColumn}";
            if (context.Database.ProviderName.Contains("SqlServer", StringComparison.Ordinal)) columns = columns.ToUpperInvariant();
            var key = "columns:" + descriptor.PhysicalStoreKey;
            if (this.overrides.TryGetValue(key, out var previous) && previous != columns) throw new InvalidOperationException("Usage aliases have incompatible scalar mappings.");
            this.overrides[key] = columns;
            if (options.PhysicalStoreId is null) return;
            key = $"resolved:{descriptor.DatabaseKey}:{feature}";
            if (this.overrides.TryGetValue(key, out previous) && previous != descriptor.PhysicalStoreKey) throw new InvalidOperationException("Usage override merges incompatible resolved table sets.");
            this.overrides[key] = descriptor.PhysicalStoreKey;
        }
    }

    /// <summary>Creates a canonical feature key from actual catalog-resolved table namespaces.</summary>
    /// <example><code>var key = StorageUsageStoreIdentity.ResolvedKey(databaseKey, feature, map);</code></example>
    public static string ResolvedKey(string databaseKey, StorageUsageFeature feature, StorageUsageTableMap map) => Hash($"{databaseKey}|{feature}|{Layout(map)}");

    private static string Layout(StorageUsageTableMap map) => "items:" + map.Items.Schema + "." + map.Items.Table + "|" + string.Join("|", map.DataTables.Select(table => "data:" + table.Schema + "." + table.Table).Concat(map.DimensionTables.Select(table => "dimensions:" + table.Schema + "." + table.Table)).Order(StringComparer.Ordinal));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
