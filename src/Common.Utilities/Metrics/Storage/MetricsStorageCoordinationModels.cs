// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies the indexed row categories held in the existing metrics state store.</summary>
/// <example><code>var kind = MetricsStorageStateKind.ResourceLease;</code></example>
public enum MetricsStorageStateKind
{
    /// <summary>The application clear fence and schema version.</summary>
    Global,

    /// <summary>One independent process writer and its retained metadata.</summary>
    RunWriter,

    /// <summary>One fenced resource collector and its coalesced on-demand request.</summary>
    ResourceLease
}

/// <summary>Describes the coordination scope of the selected provider.</summary>
/// <param name="Scope">The process, local-file, or database scope.</param>
/// <param name="SharedCoordination">Whether independent processes coordinate through the same provider.</param>
/// <param name="SharedQueries">Whether connected application instances can query one another's records.</param>
/// <example><code>if (!provider.Capabilities.SharedQueries) ShowLocalStore();</code></example>
public sealed record MetricsStorageCapabilities(string Scope, bool SharedCoordination, bool SharedQueries);

/// <summary>Seeks a bounded metadata catalog page without reading measurement payloads.</summary>
/// <param name="Kind">The exact row category.</param>
/// <param name="Now">The fixed expiration cutoff.</param>
/// <param name="Take">The maximum candidates examined.</param>
/// <param name="NodeId">An optional exact logical node for run metadata.</param>
/// <param name="Feature">An optional exact feature for resource metadata.</param>
/// <param name="Cursor">The opaque query-bound continuation.</param>
/// <example><code>var query = new MetricsStateQuery(MetricsStorageStateKind.RunWriter, now, NodeId: "worker_a");</code></example>
public sealed record MetricsStateQuery(MetricsStorageStateKind Kind, long Now, int Take = 200, string NodeId = null, string Feature = null, string Cursor = null);

/// <summary>Returns bounded detached metadata and an exact continuation.</summary>
/// <param name="Rows">The admitted nonexpired state rows.</param>
/// <param name="Cursor">The next opaque continuation.</param>
/// <param name="HasMore">Whether more candidates remain.</param>
/// <param name="Examined">The number of metadata candidates examined.</param>
/// <example><code>var runs = page.Rows;</code></example>
public sealed record MetricsStorageStatePage(IReadOnlyList<MetricsStorageState> Rows, string Cursor, bool HasMore, int Examined);

/// <summary>Provides scalar state operations used by the shared fencing protocol.</summary>
/// <example><code>var state = await store.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, token);</code></example>
public interface IMetricsStorageStateStore
{
    /// <summary>Gets the provider's actual coordination capabilities.</summary>
    /// <example><code>var scope = store.Capabilities.Scope;</code></example>
    MetricsStorageCapabilities Capabilities { get; }

    /// <summary>Reads one detached state row by its primary key.</summary>
    /// <example><code>var state = await store.ReadStateAsync(key, token);</code></example>
    Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Inserts when no row exists or replaces only the expected concurrency version.</summary>
    /// <example><code>var exchanged = await store.CompareExchangeStateAsync(next, previous.ConcurrencyVersion, token);</code></example>
    Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>Seeks a bounded, indexed state catalog page.</summary>
    /// <example><code>var page = await store.ReadStatesAsync(query, token);</code></example>
    Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default);

    /// <summary>Reads authoritative UTC Unix milliseconds for lease decisions.</summary>
    /// <example><code>var now = await store.GetUtcNowAsync(token);</code></example>
    Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default);
}

/// <summary>Identifies a collector lease transition.</summary>
/// <example><code>var action = MetricsResourceLeaseAction.Renew;</code></example>
public enum MetricsResourceLeaseAction
{
    /// <summary>Claims an unowned or expired physical resource.</summary>
    Acquire,

    /// <summary>Renews only the exact current token and fence.</summary>
    Renew,

    /// <summary>Releases only the exact current token and fence.</summary>
    Release
}

/// <summary>Requests one bounded resource transition under an admitted process writer.</summary>
/// <param name="Collector">The shared process descriptor.</param>
/// <param name="Generation">The acknowledged application clear generation.</param>
/// <param name="WriterToken">The admitted process writer token.</param>
/// <param name="ResourceId">The opaque physical resource key.</param>
/// <param name="Feature">The owning feature.</param>
/// <param name="Duration">The requested lease lifetime.</param>
/// <param name="Action">The acquire, renew, or release transition.</param>
/// <param name="Token">The retry-stable collector token.</param>
/// <param name="Fence">The last acknowledged increasing fence.</param>
/// <example><code>var request = new MetricsResourceLeaseRequest(current, generation, writer, resource, "documentstorage", duration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid());</code></example>
public sealed record MetricsResourceLeaseRequest(NodeRun Collector, long Generation, Guid WriterToken, string ResourceId, string Feature, TimeSpan Duration, MetricsResourceLeaseAction Action, Guid Token, long Fence = 0)
{
    /// <summary>Gets the optional report for this exact lease renewal.</summary>
    /// <example><code>var report = request.HealthReport;</code></example>
    public MetricsHealthReport HealthReport { get; init; }
}

/// <summary>Returns authority and a provider-clock receipt for a resource lease.</summary>
/// <param name="Owned">Whether the requested transition grants authority to this collector.</param>
/// <param name="Lease">The observed state, including pending request metadata.</param>
/// <param name="ServerNow">The provider UTC time used for this transition.</param>
/// <example><code>if (result.Owned) await SampleAsync(result.Lease.Token, result.Lease.Fence);</code></example>
public sealed record MetricsResourceLeaseResult(bool Owned, MetricsStorageState Lease, long ServerNow);

/// <summary>Coalesces a bounded on-demand measurement request into one resource state row.</summary>
/// <param name="ResourceId">The exact resource.</param>
/// <param name="Generation">The request's clear generation.</param>
/// <param name="RequestId">The idempotent request identity.</param>
/// <param name="Lifetime">The finite pending lifetime.</param>
/// <param name="Feature">Require an active lease for this exact feature. Omit for legacy feature-wide requests.</param>
/// <example><code>await protocol.RequestCollectionAsync(new(resource, generation, requestId, TimeSpan.FromSeconds(60)), token);</code></example>
public sealed record MetricsResourceCollectionRequest(string ResourceId, long Generation, Guid RequestId, TimeSpan Lifetime, string Feature = null);

/// <summary>Contains scalar state continuation fields bound to one exact catalog selection.</summary>
/// <param name="Binding">The original query hash.</param>
/// <param name="CatalogKey">The last metadata ordering key examined.</param>
/// <param name="Id">The last row identity examined.</param>
/// <example><code>var cursor = new MetricsStateCursor(binding, row.CatalogKey, row.Id);</code></example>
public sealed record MetricsStateCursor(string Binding, string CatalogKey, string Id);
