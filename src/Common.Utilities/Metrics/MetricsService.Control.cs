// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Exposes the shared runtime controls through the recording service.</summary>
/// <example><code>using var pause = await metrics.SuspendAsync();</code></example>
public sealed partial class MetricsService
{
    /// <inheritdoc />
    public bool IsCollectionEnabled => this.control.IsCollectionEnabled;

    /// <inheritdoc />
    public bool IsStorageEnabled => this.control.IsStorageEnabled;

    /// <inheritdoc />
    public TimeSpan CollectionElapsed => this.control.CollectionElapsed;

    /// <inheritdoc />
    public MetricsControlState GetState() => this.control.GetState();

    /// <inheritdoc />
    public void Enable(MetricsActivity activities = MetricsActivity.All) => this.control.Enable(activities);

    /// <inheritdoc />
    public void Disable(MetricsActivity activities = MetricsActivity.All) => this.control.Disable(activities);

    /// <inheritdoc />
    public IDisposable Suspend(MetricsActivity activities = MetricsActivity.All) => this.control.Suspend(activities);

    /// <inheritdoc />
    public ValueTask<IDisposable> SuspendAsync(MetricsActivity activities = MetricsActivity.All, CancellationToken cancellationToken = default) => this.control.SuspendAsync(activities, cancellationToken);

    /// <inheritdoc />
    public IDisposable TryBeginOperation(MetricsActivity activity) => this.control.TryBeginOperation(activity);

    /// <inheritdoc />
    public bool WasCollectionPaused(DateTimeOffset from, DateTimeOffset to) => this.control.WasCollectionPaused(from, to);

    /// <inheritdoc />
    public void AdvanceCollectionVersion() => this.control.AdvanceCollectionVersion();

}
