// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Storage;

using Application.Storage;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using IResult = Microsoft.AspNetCore.Http.IResult;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Models;

/// <summary>Maps durable usage reads and explicit background collection beneath the authorized dashboard group.</summary>
/// <example><code>StorageUsageEndpoints.Map(group, "/storage/blobs", StorageUsageFeature.Blobs);</code></example>
public static class StorageUsageEndpoints
{
    /// <summary>Maps persisted reads and a separate POST action that queues a feature-wide capture.</summary>
    /// <param name="group">The authorized dashboard route group.</param>
    /// <param name="path">The feature path relative to the dashboard group.</param>
    /// <param name="feature">The storage feature represented by the routes.</param>
    /// <example><code>StorageUsageEndpoints.Map(group, "/storage/documents", StorageUsageFeature.Documents);</code></example>
    public static void Map(RouteGroupBuilder group, string path, StorageUsageFeature feature)
    {
        group.MapGet(path + "/usage/data", (Delegate)((HttpContext context) => Read(context, feature))).ExcludeFromDescription();
        group.MapPost(path + "/usage/collect", (Delegate)((HttpContext context) => RequestCollection(context, feature))).ExcludeFromDescription();
    }

    /// <summary>Admits a same-origin collection request without waiting for the background worker.</summary>
    /// <param name="context">The request carrying the same-origin action header.</param>
    /// <param name="feature">The storage feature whose worker receives the request.</param>
    /// <returns>Accepted work metadata, or a forbidden or unavailable response.</returns>
    /// <example><code>var response = StorageUsageEndpoints.RequestCollection(context, StorageUsageFeature.Documents);</code></example>
    public static async Task<IResult> RequestCollection(HttpContext context, StorageUsageFeature feature)
    {
        var request = context.Request;
        var origin = request.Headers.Origin.ToString();
        if (!string.Equals(request.Headers["X-Requested-With"], "fetch", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(origin) && !string.Equals(origin, request.Scheme + "://" + request.Host, StringComparison.OrdinalIgnoreCase)))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var resources = context.RequestServices.GetService<MetricsResourceCoordinator>();
        if (resources is null) return Results.Problem("Snapshot collection is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        var result = await resources.RequestCollectionAsync(feature == StorageUsageFeature.Documents ? "documentstorage" : feature == StorageUsageFeature.Blobs ? "blobstorage" : "filestorage", context.RequestAborted);
        return result.IsSuccess
            ? Results.Accepted(value: new { requestId = result.Value.RequestId, result.Value.AcceptedResources, result.Value.RejectedResources, result.Value.Complete, maximumPendingSeconds = 60, message = result.Value.Complete ? "Snapshot collection requested. Pending work expires within 60 seconds. Refresh measurements to see the result." : "Snapshot collection requested for some resources. Publication was incomplete; refresh measurements and retry if needed." })
            : Results.Problem("No eligible resource is available or metrics storage is paused.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Validates bounded selectors and reads immutable snapshots and history.</summary>
    /// <example><code>var response = StorageUsageEndpoints.Read(context, StorageUsageFeature.Blobs);</code></example>
    public static async Task<IResult> Read(HttpContext context, StorageUsageFeature feature)
    {

        var client = context.Request.Query["clientId"].FirstOrDefault() ?? (feature == StorageUsageFeature.Files ? context.Request.Query["provider"].FirstOrDefault() : null);
        var scope = context.Request.Query["scope"].FirstOrDefault();
        if (string.IsNullOrEmpty(client)) client = null;
        if (string.IsNullOrEmpty(scope)) scope = null;
        if (client?.Length > 1024 || scope?.Length > 256) return Results.BadRequest("Usage selector is too long.");
        var queries = context.RequestServices.GetService<IMetricsStorageQueryService>();
        if (queries is null) return Results.Problem("Metrics storage is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        MetricsHistoryWindow window = null;
        if (DashboardIncidentRange.Requested(context.Request.Query))
        {
            if (context.Request.Query["scope"].Count > 1 || context.Request.Query["provider"].Count + context.Request.Query["clientId"].Count > 1)
                return Results.BadRequest("Repeated usage selection.");
            try
            {
                window = DashboardIncidentRange.Window(context, "6h") with
                {
                    Selector = new StorageUsageSnapshotService.HistorySelector(feature, client, scope, context.RequestServices.GetRequiredService<TimeProvider>(), context.RequestServices)
                };
            }
            catch (ArgumentException) { return Results.BadRequest("Invalid history range."); }
        }

        var query = await queries.ReadAsync(new(new(AllNodes: true), ["storage_usage"], ["storage_usage"]) { Window = window }, context.RequestAborted);
        if (!query.IsSuccess) return Results.Problem("Durable usage measurements unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        var service = StorageUsageSnapshotService.Project(window == null ? query.Value.Checkpoints.Concat(query.Value.History).ToArray() : query.Value.Checkpoints, context.RequestServices.GetRequiredService<TimeProvider>(), context.RequestServices);
        var current = service.GetSnapshot(feature);
        if (query.Value.Complete && client is not null && !current.Bindings.Any(binding => binding.ClientId == client)) return Results.BadRequest("Unknown registered client.");
        if (query.Value.Complete && feature == StorageUsageFeature.Documents && client is not null && scope is not null && !current.Bindings.Any(binding => binding.ClientId == client && binding.DocumentType == scope)) return Results.BadRequest("Document scope does not belong to the registered client.");
        if (query.Value.Complete && feature == StorageUsageFeature.Files && client is not null && scope is not null && !current.Bindings.Any(binding => binding.ClientId == client && binding.LocationName == scope)) return Results.BadRequest("Location does not belong to the registered provider.");
        context.Response.Headers.CacheControl = "no-store";
        var partial = false;
        var fields = window == null ? null : service.ProjectWindow(query.Value, feature, client, scope, out partial);
        var model = new StorageUsageSnapshotModel
        {
            Coverage = query.Value.Coverage?.WithStatus(partial, false), Fields = fields, Clients = current.Bindings,
            Snapshot = service.GetSnapshot(feature, client, scope),
            History = window != null ? [] : service.GetHistory(new() { Feature = feature, ClientId = client, Scope = scope, Take = 512 }),
            CollectionAvailable = await context.RequestServices.GetRequiredService<MetricsResourceCoordinator>().CanRequestAsync(feature == StorageUsageFeature.Documents ? "documentstorage" : feature == StorageUsageFeature.Blobs ? "blobstorage" : "filestorage", context.RequestAborted),
            Status = partial ? "partial" : query.Value.Status,
            Complete = !partial && query.Value.Complete && query.Value.HistoryComplete,
            Stale = query.Value.Stale
        };
        if (window == null) return Results.Json(model);

        var bytes = DashboardIncidentPayload.Serialize(model, () => model with
        {
            Complete = false, Status = "partial", Coverage = model.Coverage.WithStatus(true, model.Stale, "budget"),
            Fields = null, Clients = [], Snapshot = model.Snapshot with { IsPartial = true, Scopes = [], Bindings = [] }
        });
        return Results.Bytes(bytes, "application/json");
    }

    private static StorageUsageCollectionBackgroundService GetCollector(IServiceProvider services, StorageUsageFeature feature) => feature switch
    {
        StorageUsageFeature.Documents => services.GetService<DocumentStorageUsageCollectionService>(),
        StorageUsageFeature.Blobs => services.GetService<BlobStorageUsageCollectionService>(),
        StorageUsageFeature.Files => services.GetService<FileStorageUsageCollectionService>(),
        _ => null
    };
}
