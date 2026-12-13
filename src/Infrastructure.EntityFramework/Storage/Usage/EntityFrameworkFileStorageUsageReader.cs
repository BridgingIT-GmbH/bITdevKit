// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using System.Data.Common;
using Application.Storage;

/// <summary>Collects file and directory catalogs and independent bounded location samples on one diagnostics connection.</summary>
/// <example><code>var capture = await reader.CaptureAsync(connection, map, descriptor, options, profile, true, token);</code></example>
public sealed class EntityFrameworkFileStorageUsageReader
{
    /// <summary>Splits the sampling budget between file and directory metadata while retaining partial catalog fields.</summary>
    /// <example><code>var capture = await reader.CaptureAsync(connection, map, descriptor, options, profile, sqlServer, token);</code></example>
    public async Task<StorageUsageCapture> CaptureAsync(DbConnection connection, StorageUsageTableMap map, StorageUsageProviderDescriptor descriptor,
        StorageUsageCollectionOptions options, StorageUsageProviderProfile profile, bool sqlServer, CancellationToken token)
    {
        var split = options.TargetSamplePages >= 2 && options.MaxSampleRows >= 2 * options.MinimumScopeSampleCount && options.MaxSampleMetadataBytes >= 2;
        var budget = options.Snapshot();
        if (split)
        {
            budget.TargetSamplePages /= 2;
            budget.MaxSampleRows /= 2;
            budget.MaxSampleMetadataBytes /= 2;
        }

        async Task<StorageUsageCapture> Read(StorageUsageTableMap tables, StorageUsageCollectionOptions limits, StorageUsageProviderProfile verified) => sqlServer
            ? await new SqlServerStorageUsageReader().CaptureAsync(connection, tables, descriptor, limits, verified, token)
            : await new PostgresStorageUsageReader().CaptureAsync(connection, tables, descriptor, limits, verified, token);
        var files = await Read(map, budget, profile);
        var allocation = files.PhysicalSize;
        files = files with
        {
            PhysicalSize = new()
            {
                UsesDirectoryGroup = true, DataBytes = allocation.DataBytes, DirectoriesBytes = allocation.DimensionsBytes,
                DataCapturedAt = allocation.DataBytes.HasValue ? allocation.DataCapturedAt ?? allocation.CapturedAt : null,
                DirectoriesCapturedAt = allocation.DimensionsBytes.HasValue ? allocation.DimensionsCapturedAt ?? allocation.CapturedAt : null,
                IsStale = allocation.IsStale
            }
        };
        if (token.IsCancellationRequested) return files with { State = StorageUsageState.Stale, ReasonCode = "capture-timeout" };
        try
        {
            var directory = map.DimensionTables.Single();
            var directories = await Read(map with
            {
                Items = directory, DataTables = [directory], DimensionTables = [], ScopeColumn = map.DirectoryScopeColumn,
                OriginalColumn = null, StoredColumn = null
            }, budget, split ? profile : profile with { ScopedSamplingVerified = false });
            return files with
            {
                Descriptor = directories.Descriptor.Capabilities.SupportsSampling && !files.Descriptor.Capabilities.SupportsSampling
                    ? files.Descriptor with { Capabilities = files.Descriptor.Capabilities with { SupportsSampling = true } }
                    : files.Descriptor,
                PhysicalSize = files.PhysicalSize with
                {
                    DirectoriesBytes = directories.PhysicalSize.DataBytes ?? files.PhysicalSize.DirectoriesBytes,
                    DirectoriesCapturedAt = directories.PhysicalSize.DataBytes.HasValue ? directories.PhysicalSize.DataCapturedAt ?? directories.PhysicalSize.CapturedAt : files.PhysicalSize.DirectoriesCapturedAt
                },
                DirectoryCount = directories.ItemCount, DirectorySample = directories.Sample, DirectorySampleComplete = directories.SampleComplete,
                State = files.State == StorageUsageState.Available && directories.State == StorageUsageState.Available ? StorageUsageState.Available : StorageUsageState.Partial,
                ReasonCode = files.ReasonCode ?? directories.ReasonCode,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }
        catch (OperationCanceledException) { return files with { State = StorageUsageState.Stale, ReasonCode = "capture-timeout" }; }
        catch (InvalidOperationException) when (connection.State != System.Data.ConnectionState.Open) { return files with { State = StorageUsageState.Partial, ReasonCode = "directory-connection-unavailable" }; }
        catch (DbException) { return files with { State = StorageUsageState.Partial, ReasonCode = "directory-catalog-unavailable" }; }
    }
}
