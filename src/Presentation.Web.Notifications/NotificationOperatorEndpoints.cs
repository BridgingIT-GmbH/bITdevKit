namespace BridgingIT.DevKit.Presentation.Web.Notifications;

using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Notifications.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using HttpResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Registers independent operator authorization for notification routes.</summary>
/// <example><code>services.AddNotifications(configuration, notifications => notifications.AddEmail().AddEndpoints("NotificationOperators"));</code></example>
public static class NotificationOperatorRegistration
{
    /// <summary>Opts into notification metadata and operator actions under the specified host policy.</summary>
    /// <example><code>notifications.AddEndpoints("NotificationOperators");</code></example>
    public static NotificationsBuilder AddEndpoints(this NotificationsBuilder builder, string policy, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!enabled || !builder.IsEnabled) return builder;

        ArgumentException.ThrowIfNullOrWhiteSpace(policy);
        builder.Services.AddSingleton(new NotificationOperatorApiOptions(policy));
        builder.Services.AddEndpoints<NotificationOperatorEndpoints>();
        return builder;
    }

    /// <summary>Registers a dashboard test form for a notification type that has a configured transport.</summary>
    /// <example><code>services.AddNotificationAlive&lt;PrintMessage&gt;("Print", fields, createMessage);</code></example>
    public static IServiceCollection AddNotificationAlive<TMessage>(this IServiceCollection services, string label,
        IEnumerable<NotificationAliveField> fields, Func<Guid, IReadOnlyDictionary<string, string>, Result<TMessage>> createMessage)
        where TMessage : class, INotificationMessage =>
        services.AddSingleton(NotificationAliveChannel.Create(label, fields, createMessage));
}

/// <summary>Names the authorization policy governing the operational API.</summary>
/// <example><code>var options = new NotificationOperatorApiOptions("NotificationOperators");</code></example>
/// <param name="Policy">The host's notification operator policy.</param>
public sealed record NotificationOperatorApiOptions(string Policy);

/// <summary>Maps the shared metadata and mutation API for authorized operators.</summary>
/// <example><code>notifications.AddEndpoints("NotificationOperators");</code></example>
public sealed class NotificationOperatorEndpoints(NotificationOperatorApiOptions options) : EndpointsBase
{
    /// <inheritdoc />
    public override void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/_bdk/api/notifications").RequireAuthorization(options.Policy)
            .RequireAuthorization(policy => policy.RequireAuthenticatedUser())
            .WithTags("_bdk.Notifications");

        group.MapGet("", async ([AsParameters] NotificationHistoryFilter filter, NotificationOutboxQueries queries, CancellationToken ct) =>
        {
            var query = filter.ToQuery();
            if (query is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["filter"] = ["Supply a complete cursor and a valid date range. Summary search requires a bounded date range."] });
            if (filter.IncludeTotal)
            {
                var page = await queries.SearchWithTotalAsync(query, ct);
                return page.IsSuccess
                    ? Results.Ok(new { page = page.Value.Page, cursor = ReadCursor(page.Value.Page.Value, page.Value.HasMore) })
                    : ResultMapHttpExtensions.MapDefaultFailure(page);
            }

            var result = await queries.SearchAsync(query, ct);
            if (result.IsFailure) return ResultMapHttpExtensions.MapDefaultFailure(result);
            var items = result.Value.Items;
            return Results.Ok(new
            {
                items,
                cursor = ReadCursor(items, result.Value.HasMore)
            });
        }).WithName("_bdk.Notifications.History");

        group.MapGet("/stats", async (NotificationOutboxQueries queries, CancellationToken ct) =>
            MapRead(await queries.CountAsync(new(), ct))).WithName("_bdk.Notifications.Stats");

        group.MapGet("/{id:guid}", async (Guid id, NotificationOutboxQueries queries, CancellationToken ct) =>
            MapRead(await queries.FindAsync(id, ct))).WithName("_bdk.Notifications.Details");

        group.MapPost("/{id:guid}/retry", async (Guid id, NotificationOutboxOperations operations, CancellationToken ct) =>
            MapWrite(await operations.RetryAsync(id, ct))).WithName("_bdk.Notifications.Retry");
        group.MapPost("/{id:guid}/resolve", async (Guid id, NotificationResolution resolution, NotificationOutboxOperations operations, CancellationToken ct) =>
            MapWrite(await operations.ResolveAsync(id, resolution, ct))).WithName("_bdk.Notifications.Resolve");
        group.MapPost("/{id:guid}/archive", async (Guid id, NotificationOutboxOperations operations, CancellationToken ct) =>
            MapWrite(await operations.ArchiveAsync(id, ct))).WithName("_bdk.Notifications.Archive");
        group.MapDelete("/{id:guid}", async (Guid id, NotificationOutboxOperations operations, CancellationToken ct) =>
            MapWrite(await operations.PurgeAsync(id, ct))).WithName("_bdk.Notifications.Purge");
        this.IsRegistered = true;
    }

    private static string ReadCursor(IEnumerable<NotificationHistoryItem> rows, bool hasMore)
    {
        if (!hasMore) return null;
        var last = rows.Last().Status;
        return DashboardHistoryCursor.Encode(last.QueuedAtUtc, last.MessageId);
    }

    private static HttpResult MapRead<T>(Result<T> result) =>
        result.IsSuccess ? Results.Ok(result.Value) : ResultMapHttpExtensions.MapDefaultFailure(result);

    private static HttpResult MapWrite(Result result) =>
        result.IsSuccess ? Results.NoContent() : ResultMapHttpExtensions.MapDefaultFailure(result);
}

/// <summary>Supplies a metadata filter and optionally a continuation cursor.</summary>
/// <example><code>var filter = new NotificationHistoryFilter("email");</code></example>
/// <param name="Type">The exact type key.</param>
/// <param name="State">A delivery state filter.</param>
/// <param name="Archive">Active, archived or all.</param>
/// <param name="From">The first included UTC timestamp.</param>
/// <param name="Until">The last excluded UTC timestamp.</param>
/// <param name="Summary">A substring of the registered safe summary.</param>
/// <param name="Cursor">The opaque continuation from the previous page.</param>
/// <param name="Take">The requested number of rows.</param>
/// <param name="IncludeTotal">Whether to issue a separate exact count.</param>
public sealed record NotificationHistoryFilter(string Type = null, NotificationDeliveryState? State = null,
    string Archive = null, DateTimeOffset? From = null, DateTimeOffset? Until = null, string Summary = null,
    string Cursor = null, int Take = 50, bool IncludeTotal = false)
{
    /// <summary>Checks cursor and date bounds and creates the provider-neutral query.</summary>
    /// <example><code>var query = filter.ToQuery();</code></example>
    public NotificationOutboxQuery ToQuery()
    {
        if (this.From >= this.Until || this.Summary is { Length: > 0 } &&
            (this.Summary.Length > 256 || this.From is null || this.Until is null || this.Until - this.From > TimeSpan.FromDays(31)))
        {
            return null;
        }

        DateTimeOffset? before = null;
        Guid? beforeId = null;
        if (!string.IsNullOrEmpty(this.Cursor))
        {
            if (!DashboardHistoryCursor.TryDecode(this.Cursor, out var timestamp, out var id)) return null;
            before = timestamp.ToUniversalTime();
            beforeId = id;
        }

        return new(this.Type, this.State, this.Archive switch { "all" => null, "archived" => true, _ => false },
            this.From?.ToUniversalTime(), this.Until?.ToUniversalTime(), this.Summary, before, beforeId, this.Take);
    }
}
