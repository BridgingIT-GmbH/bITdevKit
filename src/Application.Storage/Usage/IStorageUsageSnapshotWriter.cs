// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Publishes completed observations independently of the read facade.</summary>
/// <example><code>writer.Publish(snapshot);</code></example>
public interface IStorageUsageSnapshotWriter
{
    /// <summary>Publishes a completed typed store measurement with authority captured before measuring.</summary>
    /// <example><code>writer.Publish(snapshot);</code></example>
    void Publish(StorageUsageSnapshot snapshot, MetricsResourceAuthority authority = null);

    /// <summary>Coalesces provisional aliases into the resolved physical store.</summary>
    /// <example><code>writer.ResolvePhysicalStoreIdentity(feature, provisional, resolved);</code></example>
    void ResolvePhysicalStoreIdentity(StorageUsageFeature feature, string provisionalKey, string resolvedKey);
}
