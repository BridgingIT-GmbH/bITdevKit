// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

/// <summary>Allows a metrics snapshot source to discard retained aggregates while collection continues.</summary>
/// <example><code>if (snapshots is IClearableMetricsSnapshotService clearable) clearable.Clear();</code></example>
public interface IClearableMetricsSnapshotService
{
    /// <summary>Clears retained measurements while preserving current work and active instrument registrations.</summary>
    /// <example><code>clearable.Clear();</code></example>
    void Clear();
}
