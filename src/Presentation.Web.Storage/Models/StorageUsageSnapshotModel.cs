// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Storage.Models;

using BridgingIT.DevKit.Application.Storage;

/// <summary>Contains a detached dashboard observation and its bounded cached history.</summary>
/// <example><code>var model = new StorageUsageSnapshotModel { Snapshot = snapshot };</code></example>
public sealed record StorageUsageSnapshotModel
{
    /// <summary>Gets the effective range and coverage of the scoped history.</summary>
    /// <example><code>var range = model.Coverage;</code></example>
    public BridgingIT.DevKit.Common.MetricsHistoryCoverage Coverage { get; init; }

    /// <summary>Gets per-field pairs of UTC milliseconds and observed values for windowed requests.</summary>
    /// <example><code>var items = model.Fields["itemCount"];</code></example>
    public IReadOnlyDictionary<string, double?[][]> Fields { get; init; }

    /// <summary>Gets durable read coverage status.</summary>
    /// <example><code>var status = model.Status;</code></example>
    public string Status { get; init; }

    /// <summary>Gets whether the requested view fit all configured query budgets.</summary>
    /// <example><code>if (!model.Complete) ShowPartial();</code></example>
    public bool Complete { get; init; }

    /// <summary>Gets whether cached data is shown because storage is paused or unavailable.</summary>
    /// <example><code>var stale = model.Stale;</code></example>
    public bool Stale { get; init; }

    /// <summary>Gets the selected cached measurements and availability.</summary>
    /// <example><code>var snapshot = model.Snapshot;</code></example>
    public StorageUsageSnapshot Snapshot { get; init; }

    /// <summary>Gets all registered client selectors, including clients outside the current selection.</summary>
    /// <example><code>var clients = model.Clients;</code></example>
    public IReadOnlyList<StorageUsageClientBinding> Clients { get; init; } = [];

    /// <summary>Gets bounded historical observations of the selected scope.</summary>
    /// <example><code>var history = model.History;</code></example>
    public IReadOnlyList<StorageUsageScopeSnapshot> History { get; init; } = [];

    /// <summary>Gets whether the feature's background worker can accept a collection request.</summary>
    /// <example><code>var canCollect = model.CollectionAvailable;</code></example>
    public bool CollectionAvailable { get; init; }
}
