// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Reads immutable, process-local usage views without performing database work.</summary>
/// <example><code>var view = snapshots.GetSnapshot(StorageUsageFeature.Blobs);</code></example>
public interface IStorageUsageSnapshotService
{
    /// <summary>Returns the current feature or selected registered-client/scope view.</summary>
    /// <example><code>var view = snapshots.GetSnapshot(StorageUsageFeature.Documents, clientId);</code></example>
    StorageUsageSnapshot GetSnapshot(StorageUsageFeature feature, string clientId = null, string scope = null);

    /// <summary>Atomically pairs immutable cached sources with their original publication authority without provider access.</summary>
    /// <example><code>var sources = snapshots.GetCapturedSources(StorageUsageFeature.Blobs);</code></example>
    IReadOnlyList<(StorageUsageSnapshot Snapshot, MetricsResourceAuthority Authority)> GetCapturedSources(StorageUsageFeature feature);

    /// <summary>Returns bounded retained observations in chronological order.</summary>
    /// <example><code>var points = snapshots.GetHistory(new() { Feature = StorageUsageFeature.Blobs });</code></example>
    IReadOnlyList<StorageUsageScopeSnapshot> GetHistory(StorageUsageHistoryQuery query);
}
