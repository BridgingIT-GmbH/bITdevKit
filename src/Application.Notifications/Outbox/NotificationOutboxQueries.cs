namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Logging;

/// <summary>Reads operator-visible metadata through the selected notification store.</summary>
/// <example><code>var result = await queries.SearchAsync(new(), cancellationToken);</code></example>
public sealed class NotificationOutboxQueries(INotificationOutboxStore store, ILogger<NotificationOutboxQueries> logger)
{
    /// <summary>Reads a bounded page and the cursor for the next page, when available.</summary>
    /// <example><code>await queries.SearchAsync(new(TypeKey: "email"), cancellationToken);</code></example>
    public Task<Result<NotificationHistoryPage>> SearchAsync(NotificationOutboxQuery query, CancellationToken cancellationToken) =>
        this.ReadAsync(async () =>
        {
            var limit = this.GetPageSize(query.Limit);
            var rows = await store.SearchAsync(query with { Limit = limit + 1 }, cancellationToken);
            var visible = rows.Take(limit).Select(Map).ToArray();
            return Result<NotificationHistoryPage>.Success(new(visible, rows.Count > limit));
        }, cancellationToken);

    /// <summary>Reads a metadata page and an explicit total for the same filters.</summary>
    /// <example><code>await queries.SearchWithTotalAsync(new(), cancellationToken);</code></example>
    public async Task<Result<NotificationCountedHistoryPage>> SearchWithTotalAsync(
        NotificationOutboxQuery query, CancellationToken cancellationToken)
    {
        var page = await this.SearchAsync(query, cancellationToken);
        if (page.IsFailure) return Result<NotificationCountedHistoryPage>.Failure().WithErrors(page.Errors);
        var count = await this.CountAsync(query, cancellationToken);
        if (count.IsFailure) return Result<NotificationCountedHistoryPage>.Failure().WithErrors(count.Errors);
        var items = ResultPaged<NotificationHistoryItem>.Success(page.Value.Items, count.Value, pageSize: this.GetPageSize(query.Limit));
        return Result<NotificationCountedHistoryPage>.Success(new(items, page.Value.HasMore));
    }

    /// <summary>Clamps the requested page size to the store's history limit, reserving one row to detect continuation.</summary>
    /// <example><code>var pageSize = queries.GetPageSize(50);</code></example>
    public int GetPageSize(int requested) => Math.Clamp(requested, 1, Math.Clamp(store.HistoryReadLimit - 1, 1, 199));

    /// <summary>Reads the metadata for one retained notification.</summary>
    /// <example><code>await queries.FindAsync(id, cancellationToken);</code></example>
    public Task<Result<NotificationHistoryItem>> FindAsync(Guid id, CancellationToken cancellationToken) =>
        this.ReadAsync(async () => await store.FindAsync(id, cancellationToken) is { } row
            ? Result<NotificationHistoryItem>.Success(Map(row))
            : Result<NotificationHistoryItem>.Failure(new NotFoundError()), cancellationToken);

    /// <summary>Counts notifications matching the filters, without loading their payloads.</summary>
    /// <example><code>await queries.CountAsync(new(), cancellationToken);</code></example>
    public Task<Result<long>> CountAsync(NotificationOutboxQuery query, CancellationToken cancellationToken) =>
        this.ReadAsync(async () => Result<long>.Success(await store.CountAsync(query, cancellationToken)), cancellationToken);

    private async Task<Result<T>> ReadAsync<T>(Func<Task<Result<T>>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError("Notification history query failed ({ErrorType})", exception.GetType().Name);
            return Result<T>.Failure(new NotificationError("The notification history could not be read."));
        }
    }

    private static NotificationHistoryItem Map(NotificationOutboxRecord row) =>
        new(row.ToStatus(), row.Summary, row.AcceptedAt, row.Resolution, row.LastDisposition);
}

/// <summary>Contains a cursor page of safe notification metadata.</summary>
/// <example><code>var next = page.HasMore ? page.Items.Last().Status.MessageId : (Guid?)null;</code></example>
/// <param name="Items">The results in reverse FIFO order.</param>
/// <param name="HasMore">Whether more results match the filters.</param>
public sealed record NotificationHistoryPage(IReadOnlyList<NotificationHistoryItem> Items, bool HasMore);

/// <summary>Contains an exact total and the continuation state of a bounded history query.</summary>
/// <example><code>var total = history.Page.TotalCount;</code></example>
/// <param name="Page">The typed paged result with the exact total.</param>
/// <param name="HasMore">Whether another cursor can be issued.</param>
public sealed record NotificationCountedHistoryPage(ResultPaged<NotificationHistoryItem> Page, bool HasMore);

/// <summary>Contains operator-visible notification metadata.</summary>
/// <example><code>var state = item.Status.State;</code></example>
/// <param name="Status">The durable delivery state and diagnostics.</param>
/// <param name="Summary">The optional type-provided safe label.</param>
/// <param name="AcceptedAt">The confirmed provider acceptance timestamp.</param>
/// <param name="Resolution">The recorded operator resolution.</param>
/// <param name="LastDisposition">The most recent transport disposition.</param>
public sealed record NotificationHistoryItem(
    NotificationStatus Status, string Summary, DateTimeOffset? AcceptedAt, NotificationResolution? Resolution,
    NotificationTransportDisposition? LastDisposition);
