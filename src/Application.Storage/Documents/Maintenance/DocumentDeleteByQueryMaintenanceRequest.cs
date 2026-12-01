// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Describes a bounded deletion of documents matching a query on a named client.</summary>
/// <typeparam name="T">The type handled by the named document client.</typeparam>
/// <param name="ClientName">The registered document client name.</param>
/// <param name="Query">The query used to discover candidate keys at execution time.</param>
/// <param name="Options">The candidate limit and deletion behavior.</param>
/// <example><code>var request = new DocumentDeleteByQueryMaintenanceRequest&lt;Report&gt;("archive", query, new() { MaxItems = 100, DryRun = true });</code></example>
public sealed record DocumentDeleteByQueryMaintenanceRequest<T>(
    string ClientName,
    DocumentQuery Query,
    DocumentDeleteByQueryOptions Options)
    where T : class, new()
{
    /// <summary>Gets optional deadlines for waiting and executing this request.</summary>
    /// <example><code>var limited = request with { WorkOptions = new() { ExecutionTimeout = TimeSpan.FromMinutes(2) } };</code></example>
    public BackgroundWorkOptions WorkOptions { get; init; }
}
