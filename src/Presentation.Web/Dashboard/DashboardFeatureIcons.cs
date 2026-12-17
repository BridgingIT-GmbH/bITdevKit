// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using System.Collections.Frozen;
using System.Xml.Linq;
using Microsoft.AspNetCore.Html;

/// <summary>
/// Resolves built-in dashboard page keys to the embedded, theme-aware feature SVGs.
/// </summary>
/// <example>
/// <code>
/// var modules = DashboardFeatureIcons.GetSvg("modules");
/// var integrations = DashboardFeatureIcons.GetSvg("integrations");
/// </code>
/// </example>
public static class DashboardFeatureIcons
{
    private const string ResourcePrefix = "BridgingIT.DevKit.Presentation.Web.Dashboard.Icons.";

    private static readonly FrozenDictionary<string, HtmlString> Icons = new Dictionary<string, string>
    {
        ["dashboard.overview"] = "dashboard",
        ["dashboard.system"] = "system",
        ["modules"] = "modules",
        ["metrics"] = "metrics",
        ["profiling"] = "profiling",
        ["profiling.operations"] = "profiling-operations",
        ["profiling.requests"] = "profiling-requests",
        ["health"] = "health",
        ["integrations"] = "integrations",
        ["secrets"] = "secrets",
        ["services"] = "background-worker",
        ["identity"] = "identity",
        ["logging.logs"] = "log-entries",
        ["logging.errors"] = "errors",
        ["logging.stream"] = "streams",
        ["console"] = "console-commands",
        ["mcp"] = "mcp",
        ["broadcasting"] = "broadcasting",
        ["jobs"] = "jobs",
        ["orchestrations"] = "orchestrations",
        ["messaging"] = "messaging",
        ["queueing"] = "queueing",
        ["application.caching"] = "application-caching",
        ["storage.files"] = "storage-files",
        ["storage.documents"] = "storage-documents",
        ["storage.blobs"] = "storage-blobs",
        ["storage.permalinks"] = "storage-permalinks",
        ["change-history"] = "change-history",
        ["auditing"] = "auditing",
        ["entities"] = "entities"
    }.ToFrozenDictionary(pair => pair.Key, pair => LoadSvg(pair.Value), StringComparer.Ordinal);

    /// <summary>Gets decorative SVG markup for use beside a dashboard label.</summary>
    /// <param name="pageKey">The case-sensitive key of the built-in page.</param>
    /// <returns>The embedded icon, or <see langword="null"/> for a missing or unknown key.</returns>
    /// <example><code>var icon = DashboardFeatureIcons.GetSvg("secrets");</code></example>
    public static HtmlString GetSvg(string pageKey) =>
        pageKey is not null && Icons.TryGetValue(pageKey, out var icon) ? icon : null;

    private static HtmlString LoadSvg(string featureId)
    {
        using var stream = typeof(DashboardFeatureIcons).Assembly.GetManifestResourceStream($"{ResourcePrefix}{featureId}.svg")
            ?? throw new InvalidOperationException($"Dashboard feature icon '{featureId}' is not embedded.");
        var svg = XElement.Load(stream);
        svg.Elements(svg.Name.Namespace + "title").Remove();
        svg.SetAttributeValue("role", null);
        svg.SetAttributeValue("aria-labelledby", null);
        svg.SetAttributeValue("aria-hidden", "true");
        svg.SetAttributeValue("focusable", "false");
        svg.SetAttributeValue("class", "dashboard-feature-icon me-2");
        svg.SetAttributeValue("data-dashboard-icon", featureId);

        // Markup comes only from the embedded canonical assets, never from page input.
        return new HtmlString(svg.ToString(SaveOptions.DisableFormatting));
    }
}
