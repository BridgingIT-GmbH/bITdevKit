// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Reads durable contributions without sampling features or overlaying unflushed local state.</summary>
/// <example><code>var result = await queries.ReadAsync(new(selection, ["app_metrics"]), token);</code></example>
public interface IMetricsStorageQueryService
{
    /// <summary>Reads bounded checkpoints and requested historical sources under one deadline and budget.</summary>
    /// <example><code>var result = await queries.ReadAsync(query, token);</code></example>
    Task<Result<MetricsStorageReadResult>> ReadAsync(MetricsStorageReadQuery query, CancellationToken cancellationToken = default);

    /// <summary>Reads one bounded retained-node/run catalog page.</summary>
    /// <example><code>var choices = await queries.ReadRunsAsync(null, token);</code></example>
    Task<Result<MetricsRunPage>> ReadRunsAsync(MetricsStateQuery query = null, CancellationToken cancellationToken = default);

    /// <summary>Reads one page of shared checkpoints and joins the current leases without loading histories.</summary>
    /// <param name="source">The registered source key.</param>
    /// <param name="feature">The exact feature that owns the resources.</param>
    /// <param name="cursor">The previous page's continuation for this source, feature and clear generation.</param>
    /// <param name="cancellationToken">Cancels the catalog read.</param>
    /// <returns>A bounded page, a stale cached page during a pause or outage, or a failure if unavailable or invalid.</returns>
    /// <example><code>var result = await queries.ReadResourcesAsync("database_metrics", "database", cursor, token);</code></example>
    Task<Result<MetricsResourcePage>> ReadResourcesAsync(string source, string feature, string cursor = null, CancellationToken cancellationToken = default);

    /// <summary>Invalidates local read caches after a confirmed clear without provider I/O.</summary>
    /// <example><code>queries.Invalidate();</code></example>
    void Invalidate();
}

/// <summary>Selects durable source data with explicit ownership and optional history.</summary>
/// <param name="Selection">The pinned logical-node/run or All nodes selection.</param>
/// <param name="Sources">At most 32 registered source keys.</param>
/// <param name="HistorySources">The subset whose exact streams contain historical samples.</param>
/// <param name="From">An optional inclusive Unix millisecond observation boundary.</param>
/// <param name="To">An optional inclusive Unix millisecond observation ceiling.</param>
/// <param name="CheckpointsAfter">Optional provider continuations from an incomplete result.</param>
/// <param name="ResourceIds">Exact shared resources only. Null keeps the full ownership selection and an empty list selects nothing.</param>
/// <example><code>var query = new MetricsStorageReadQuery(new("worker_a"), ["system_metrics"], ["system_metrics"]);</code></example>
public sealed record MetricsStorageReadQuery(MetricsViewSelection Selection, IReadOnlyList<string> Sources, IReadOnlyList<string> HistorySources = null,
    long? From = null, long? To = null, IReadOnlyDictionary<string, string> CheckpointsAfter = null, IReadOnlyList<string> ResourceIds = null)
{
    /// <summary>Requests tiered interval history. Omit to keep the legacy bounded raw query.</summary>
    /// <example><code>var request = query with { Window = new(start, end) };</code></example>
    public MetricsHistoryWindow Window { get; init; }
}

/// <summary>Pairs a retained shared observation with its lease status at discovery time.</summary>
/// <param name="Checkpoint">The retained observation and its collector provenance.</param>
/// <param name="Active">True for a live lease, false for a confirmed inactive resource or null when the budget prevented a check.</param>
/// <example><code>var eligible = resource.Active == true;</code></example>
public sealed record MetricsStoredResource(MetricsStorageRecord Checkpoint, bool? Active);

/// <summary>Returns one bounded page of shared resources independently of the selected node and run.</summary>
/// <param name="Resources">Retained checkpoints and their lease status.</param>
/// <param name="Cursor">The opaque continuation, when another page is available.</param>
/// <param name="HasMore">Whether another checkpoint page can be requested.</param>
/// <param name="Complete">Whether the page and its eligibility checks fit the query budget.</param>
/// <param name="Stale">Whether the service returned cached observations during a pause or outage.</param>
/// <param name="Generation">The clear boundary shared by all observations.</param>
/// <param name="Capabilities">The store's actual coordination and query scope.</param>
/// <example><code>var active = page.Resources.Where(resource => resource.Active == true);</code></example>
public sealed record MetricsResourcePage(IReadOnlyList<MetricsStoredResource> Resources, string Cursor, bool HasMore, bool Complete, bool Stale,
    long Generation, MetricsStorageCapabilities Capabilities);

/// <summary>Returns detached durable observations and explicit coverage without fabricating missing values.</summary>
/// <param name="Generation">The application clear boundary read by the query.</param>
/// <param name="RefreshedAtUtc">The local refresh time, separate from each observation's timestamp.</param>
/// <param name="Checkpoints">Independent latest contributions, including shared resources once.</param>
/// <param name="History">Actual retained samples with owner and run metadata.</param>
/// <param name="Complete">Whether all admitted checkpoint pages fit the view budget.</param>
/// <param name="HistoryComplete">Whether all requested stream histories fit the view budget.</param>
/// <param name="Stale">Whether a paused or unavailable provider prevented a fresh read.</param>
/// <param name="Status">The ready, partial, paused, or stale state.</param>
/// <param name="CheckpointsAfter">Query-bound source/owner continuations for incomplete checkpoint reads.</param>
/// <example><code>if (!result.Complete) ShowPartialCoverage();</code></example>
public sealed record MetricsStorageReadResult(long Generation, DateTimeOffset RefreshedAtUtc, IReadOnlyList<MetricsStorageRecord> Checkpoints,
    IReadOnlyList<MetricsStorageRecord> History, bool Complete, bool HistoryComplete, bool Stale, string Status, IReadOnlyDictionary<string, string> CheckpointsAfter)
{
    /// <summary>Gets the accepted half-open history range.</summary>
    /// <example><code>var window = result.Window;</code></example>
    public MetricsHistoryWindow Window { get; init; }

    /// <summary>Gets the chart coverage independently of HTTP response status.</summary>
    /// <example><code>var reasons = result.Coverage?.Reasons;</code></example>
    public MetricsHistoryCoverage Coverage { get; init; }

    /// <summary>Gets verified derived observations separate from raw history payloads.</summary>
    /// <example><code>var count = result.Summaries.Count;</code></example>
    public IReadOnlyList<MetricsHistoryBucket> Summaries { get; init; } = [];

    /// <summary>Gets the selected provider's actual read and coordination scope.</summary>
    /// <example><code>var local = !result.Capabilities.SharedQueries;</code></example>
    public MetricsStorageCapabilities Capabilities { get; init; }

    /// <summary>Gets the total indexed header candidates examined across admitted subqueries.</summary>
    /// <example><code>var examined = result.Examined;</code></example>
    public long Examined { get; init; }

    /// <summary>Gets the shared provider page count used by this view.</summary>
    /// <example><code>var pages = result.Pages;</code></example>
    public int Pages { get; init; }

    /// <summary>Gets the admitted detached payload and header byte charge.</summary>
    /// <example><code>var bytes = result.Bytes;</code></example>
    public long Bytes { get; init; }

    /// <summary>Gets requested sources without retained checkpoints for this selection.</summary>
    /// <example><code>var unavailable = result.MissingSources;</code></example>
    public IReadOnlyList<string> MissingSources { get; init; } = [];
}

/// <summary>Describes a retained run independently of measurement age or inferred process liveness.</summary>
/// <param name="Node">The original shared descriptor.</param>
/// <param name="LastWriterSeenAt">The provider UTC time of last writer admission.</param>
/// <param name="WriterLeaseExpiresAt">The provider writer lease expiry, not proof of process death.</param>
/// <param name="ReferencedUntil">The latest known reference expiry.</param>
/// <example><code>var label = run.Node.NodeId + ": " + run.Node.RunId;</code></example>
public sealed record MetricsStoredRun(NodeRun Node, long LastWriterSeenAt, long WriterLeaseExpiresAt, long ReferencedUntil);

/// <summary>Returns one bounded run selector page, including historical/offline descriptors.</summary>
/// <param name="Runs">The valid retained run metadata.</param>
/// <param name="Cursor">The next opaque catalog continuation.</param>
/// <param name="HasMore">Whether more metadata candidates exist.</param>
/// <param name="Stale">Whether cached paused data is being shown.</param>
/// <example><code>var next = page.Cursor;</code></example>
public sealed record MetricsRunPage(IReadOnlyList<MetricsStoredRun> Runs, string Cursor, bool HasMore, bool Stale);
