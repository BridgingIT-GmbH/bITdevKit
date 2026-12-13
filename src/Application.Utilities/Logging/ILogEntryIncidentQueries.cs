// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Utilities;

/// <summary>Identifies providers that enforce precise exclusive intervals before paging and aggregation.</summary>
/// <example><code>if (logs is ILogEntryIncidentQueries queries) await queries.GetCapabilitiesAsync(token);</code></example>
public interface ILogEntryIncidentQueries
{
    /// <summary>Reports whether canonical node and run columns can be filtered with indexes.</summary>
    /// <example><code>var indexed = await queries.GetCapabilitiesAsync(token);</code></example>
    Task<bool> GetCapabilitiesAsync(CancellationToken cancellationToken = default);

    /// <summary>Counts only active rows matching the same incident request as the detail page.</summary>
    /// <example><code>var counts = await queries.GetIncidentStatisticsAsync(request, token);</code></example>
    Task<LogEntryStatisticsModel> GetIncidentStatisticsAsync(LogEntryQueryRequest request, CancellationToken cancellationToken = default);
}
