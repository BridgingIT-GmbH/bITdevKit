// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Storage.Models;

using BridgingIT.DevKit.Application.Storage;

/// <summary>Identifies one Usage page without opening storage clients.</summary>
/// <param name="RootPath">The dashboard-prefixed feature path.</param>
/// <param name="Feature">The selected feature.</param>
/// <example><code>var model = new StorageUsageDashboardModel("/dashboard/storage/blobs", StorageUsageFeature.Blobs);</code></example>
public sealed record StorageUsageDashboardModel(string RootPath, StorageUsageFeature Feature);
