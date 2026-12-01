// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Describes a bounded prefix deletion for a named blob store.</summary>
/// <param name="StoreName">The registered blob-store client name.</param>
/// <param name="Container">The target blob container.</param>
/// <param name="Prefix">The prefix used to select candidates at execution time.</param>
/// <param name="Options">The bounds and deletion behavior for this request.</param>
/// <example><code>var request = new BlobDeletePrefixMaintenanceRequest("reports", "exports", "temp/", new() { MaxItems = 100, DryRun = true });</code></example>
public sealed record BlobDeletePrefixMaintenanceRequest(
    string StoreName,
    string Container,
    string Prefix,
    BlobDeletePrefixOptions Options)
{
    /// <summary>Gets optional deadlines for waiting and executing this request.</summary>
    /// <example><code>var limited = request with { WorkOptions = new() { MaxQueueAge = TimeSpan.FromMinutes(5) } };</code></example>
    public BackgroundWorkOptions WorkOptions { get; init; }
}
