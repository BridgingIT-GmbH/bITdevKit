// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

/// <summary>Describes a dashboard chart and its expansion control.</summary>
/// <param name="Title">Identifies the chart in the card and the expanded view.</param>
/// <param name="Help">Explains how to interpret the series.</param>
/// <param name="Unit">Optional unit or scale displayed beside the title.</param>
/// <param name="CanExpand">Whether the chart can be opened before the first data refresh.</param>
/// <example><code>new DashboardChartHeaderModel("Request rate", "Requests started and completed per second.", "requests/s");</code></example>
public sealed record DashboardChartHeaderModel(string Title, string Help, string Unit = null, bool CanExpand = true);
