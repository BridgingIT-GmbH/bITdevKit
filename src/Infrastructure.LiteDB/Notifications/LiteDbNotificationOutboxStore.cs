namespace BridgingIT.DevKit.Infrastructure.LiteDb;

using System.Text.RegularExpressions;

using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;

/// <summary>Uses the shared LiteDB database to persist all notification types.</summary>
/// <example><code>notifications.WithLiteDbOutbox();</code></example>
public sealed class LiteDbNotificationOutboxStore(
    LiteDbFeatureDatabase database, TimeProvider clock, IDatabaseReadyService readiness = null, string databaseReadyName = null)
    : INotificationOutboxStore
{
    /// <summary>Waits for the optional named database initialization signal.</summary>
    /// <example><code>await store.WaitUntilReadyAsync(cancellationToken);</code></example>
    public Task WaitUntilReadyAsync(CancellationToken cancellationToken) =>
        readiness?.WaitForReadyAsync(databaseReadyName, cancellationToken: cancellationToken) ?? Task.CompletedTask;

    private static readonly BsonMapper Mapper = CreateMapper();
    private readonly string metadataName = database.Options.CollectionPrefix + "_metadata";
    private readonly string partsName = database.Options.CollectionPrefix + "_parts";
    private readonly string payloadName = database.Options.CollectionPrefix + "_payloads";
    private readonly int materializationLimit = database.Options.MaxMaterializedRows;
    private volatile bool initialized;

    /// <inheritdoc />
    public int HistoryReadLimit => Math.Min(200, this.materializationLimit);

    /// <inheritdoc />
    public Task<Result<NotificationReceipt>> AdmitAsync(NotificationOutboxRecord record, NotificationPayload payload, CancellationToken cancellationToken) =>
        this.WriteAsync(native =>
        {
            var rows = this.Rows(native);
            if (rows.FindById(record.Id) is { } existing)
            {
                return NotificationOutboxOperations.Duplicate(Decode(existing), record.TypeKey, record.Fingerprint, record);
            }

            record.QueuedAt = StoreTime(clock.GetUtcNow());
            record.NextAttemptAt = record.NextAttemptAt > record.QueuedAt ? record.NextAttemptAt : record.QueuedAt;
            rows.Insert(Encode(record));
            this.Payloads(native).Insert(new BsonDocument { ["_id"] = record.Id, ["Data"] = payload.Data });
            for (var index = 0; index < payload.Parts.Count; index++)
            {
                this.Parts(native).Insert(new BsonDocument
                {
                    ["NotificationId"] = record.Id, ["Position"] = index, ["Data"] = payload.Parts[index]
                });
            }

            return Result<NotificationReceipt>.Success(new(record.Id, record.QueuedAt));
        }, cancellationToken);

    /// <inheritdoc />
    public Task<NotificationOutboxRecord> FindAsync(Guid id, CancellationToken cancellationToken) =>
        this.InspectAsync(native => this.Rows(native).FindById(id) is { } row ? Decode(row) : null, cancellationToken);

    /// <inheritdoc />
    public Task<NotificationPayload> LoadPayloadAsync(Guid id, CancellationToken cancellationToken) =>
        this.InspectAsync(native =>
        {
            var data = this.Payloads(native).FindById(id)?["Data"].AsBinary;
            if (data is null) return null;
            var parts = this.Parts(native).Query().Where(BsonExpression.Create("$.NotificationId = @0", id))
                .OrderBy("$.Position").ToList().Select(part => part["Data"].AsBinary).ToArray();
            return new NotificationPayload(data, parts);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<NotificationOutboxRecord>> SelectDueAsync(IReadOnlyCollection<string> supported, int limit, CancellationToken cancellationToken)
    {
        if (supported.Count == 0) return Task.FromResult<IReadOnlyList<NotificationOutboxRecord>>([]);
        var now = StoreTime(clock.GetUtcNow());
        return this.SelectAsync(BsonExpression.Create(
            "$.DueAt <= @0 AND $.DeliveryKey IN @1 AND ($.ExpiresAt = null OR $.ExpiresAt > @0)",
            now.ToUnixTimeMilliseconds(), new BsonArray(supported.Select(key => new BsonValue(key)))), "$.OrderKey", limit, false, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<NotificationOutboxRecord>> SearchAsync(NotificationOutboxQuery query, CancellationToken cancellationToken) =>
        this.SelectAsync(Filter(query, true), "$.OrderKey", Math.Clamp(query.Limit, 1, 200), true, cancellationToken);

    /// <inheritdoc />
    public Task<long> CountAsync(NotificationOutboxQuery query, CancellationToken cancellationToken) =>
        this.InspectAsync(native => this.Rows(native).LongCount(Filter(query, false)), cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryWriteAsync(NotificationOutboxRecord row, Guid revision, Guid? requiredLeaseToken, CancellationToken cancellationToken) =>
        this.WriteAsync(native =>
        {
            var rows = this.Rows(native);
            var document = rows.FindById(row.Id);
            if (document is null) return false;
            var current = Decode(document);
            var now = StoreTime(clock.GetUtcNow());
            if (current.Revision != revision ||
                requiredLeaseToken.HasValue && (current.LeaseToken != requiredLeaseToken || current.LeaseExpiresAt is not { } lease || lease <= now) ||
                !requiredLeaseToken.HasValue && current.LeaseExpiresAt > now ||
                !requiredLeaseToken.HasValue && row.State == NotificationDeliveryState.Leased &&
                    (current.State != NotificationDeliveryState.Pending || current.ArchivedAt.HasValue ||
                        current.NextAttemptAt > now || current.ExpiresAt <= now) ||
                requiredLeaseToken.HasValue && row.State == NotificationDeliveryState.Leased && row.AttemptStartedAt.HasValue &&
                    !current.AttemptStartedAt.HasValue && current.ExpiresAt <= now)
            {
                return false;
            }

            row.Revision = Guid.NewGuid();
            return rows.Update(Encode(row));
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<NotificationOutboxRecord>> SelectMaintenanceAsync(
        NotificationMaintenanceKind kind, DateTimeOffset cutoff, int limit, CancellationToken cancellationToken,
        IReadOnlyCollection<string> supported = null)
    {
        var index = kind switch
        {
            NotificationMaintenanceKind.Recover => "$.RecoverAt",
            NotificationMaintenanceKind.Expire => "$.ExpireAt",
            NotificationMaintenanceKind.Archive => "$.ArchiveEligibleAt",
            NotificationMaintenanceKind.Purge => "$.PurgeEligibleAt",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (supported is { Count: 0 }) return Task.FromResult<IReadOnlyList<NotificationOutboxRecord>>([]);
        var filter = supported is null ? BsonExpression.Create(index + " <= @0", cutoff.ToUnixTimeMilliseconds()) :
            BsonExpression.Create(index + " <= @0 AND $.DeliveryKey IN @1", cutoff.ToUnixTimeMilliseconds(),
                new BsonArray(supported.Select(key => new BsonValue(key))));
        return this.SelectAsync(filter, index, limit, false, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> PurgeAsync(Guid id, Guid revision, CancellationToken cancellationToken) =>
        this.WriteAsync(native =>
        {
            var rows = this.Rows(native);
            var document = rows.FindById(id);
            if (document is null) return false;
            var row = Decode(document);
            if (row.ArchivedAt is null || row.Revision != revision) return false;

            this.Parts(native).DeleteMany(BsonExpression.Create("$.NotificationId = @0", id));
            this.Payloads(native).Delete(id);
            return rows.Delete(id);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(StoreTime(clock.GetUtcNow()));
    }

    private async Task<T> WriteAsync<T>(Func<LiteDatabase, T> write, CancellationToken cancellationToken)
    {
        this.EnsureReady();
        var result = await database.ExecuteNativeAsync(native =>
        {
            if (!this.initialized)
            {
                var rows = this.Rows(native);
                this.Parts(native).EnsureIndex("notificationOwner", "$.NotificationId");
                rows.EnsureIndex("notificationDue", "$.DueAt");
                rows.EnsureIndex("notificationRecover", "$.RecoverAt");
                rows.EnsureIndex("notificationExpire", "$.ExpireAt");
                rows.EnsureIndex("notificationHistory", "$.OrderKey");
                rows.EnsureIndex("notificationArchive", "$.ArchiveEligibleAt");
                rows.EnsureIndex("notificationPurge", "$.PurgeEligibleAt");
            }

            return write(native);
        }, cancellationToken);
        this.initialized = true;
        return result;
    }

    private Task<IReadOnlyList<NotificationOutboxRecord>> SelectAsync(
        BsonExpression predicate, string order, int limit, bool descending, CancellationToken cancellationToken) =>
        this.InspectAsync<IReadOnlyList<NotificationOutboxRecord>>(native => this.Rows(native).Query()
            .Where(predicate).OrderBy(BsonExpression.Create(order), descending ? -1 : 1)
            .Limit(Math.Min(limit, this.materializationLimit)).ToList().Select(Decode).ToArray(), cancellationToken);

    private Task<T> InspectAsync<T>(Func<LiteDatabase, T> inspect, CancellationToken cancellationToken)
    {
        this.EnsureReady();
        return database.InspectAsync(inspect, cancellationToken);
    }

    private void EnsureReady()
    {
        if (readiness is not null && !readiness.IsReady(databaseReadyName))
            throw new InvalidOperationException("The notification outbox database is not ready.");
    }

    private ILiteCollection<BsonDocument> Rows(LiteDatabase native) => native.GetCollection(this.metadataName);

    private ILiteCollection<BsonDocument> Payloads(LiteDatabase native) => native.GetCollection(this.payloadName);

    private ILiteCollection<BsonDocument> Parts(LiteDatabase native) => native.GetCollection(this.partsName);

    private static BsonDocument Encode(NotificationOutboxRecord row)
    {
        var pending = row.ArchivedAt is null && row.State == NotificationDeliveryState.Pending;
        var document = Mapper.ToDocument(row);
        document["Archived"] = row.ArchivedAt.HasValue;
        document["StateCode"] = (int)row.State;
        document["OrderKey"] = OrderKey(row.QueuedAt, row.Id);
        document["DueAt"] = pending ? row.NextAttemptAt.ToUnixTimeMilliseconds() : long.MaxValue;
        document["RecoverAt"] = row.State == NotificationDeliveryState.Leased ? row.LeaseExpiresAt?.ToUnixTimeMilliseconds() ?? long.MaxValue : long.MaxValue;
        document["ExpireAt"] = pending ? row.ExpiresAt?.ToUnixTimeMilliseconds() ?? long.MaxValue : long.MaxValue;
        document["ArchiveEligibleAt"] = row.ArchivedAt is null && NotificationOutboxOperations.IsComplete(row.State)
            ? row.CompletedAt?.ToUnixTimeMilliseconds() ?? long.MaxValue : long.MaxValue;
        document["PurgeEligibleAt"] = row.ArchivedAt?.ToUnixTimeMilliseconds() ?? long.MaxValue;
        return document;
    }

    private static BsonMapper CreateMapper()
    {
        var mapper = new BsonMapper();
        mapper.RegisterType<DateTimeOffset>(value => new BsonValue(value.ToUnixTimeMilliseconds()),
            value => DateTimeOffset.FromUnixTimeMilliseconds(value.AsInt64));
        return mapper;
    }

    private static DateTimeOffset StoreTime(DateTimeOffset time) =>
        DateTimeOffset.FromUnixTimeMilliseconds(time.ToUnixTimeMilliseconds());

    private static NotificationOutboxRecord Decode(BsonDocument document) => Mapper.ToObject<NotificationOutboxRecord>(document);

    private static string OrderKey(DateTimeOffset timestamp, Guid id) =>
        FormattableString.Invariant($"{(ulong)(timestamp.ToUnixTimeMilliseconds() ^ long.MinValue):D20}:{id:N}");

    private static BsonExpression Filter(NotificationOutboxQuery query, bool cursor)
    {
        var expressions = new List<string>();
        var parameters = new List<BsonValue>();
        if (query.Archived is { } archived) Add("$.Archived =", archived);
        if (query.TypeKey is { Length: > 0 } key) Add("$.TypeKey =", key);
        if (query.State is { } state) Add("$.StateCode =", (int)state);
        if (query.From is { } from) Add("$.QueuedAt >=", from.ToUnixTimeMilliseconds());
        if (query.Until is { } until) Add("$.QueuedAt <", until.ToUnixTimeMilliseconds());
        if (query.Summary is { Length: > 0 } summary) Add("IS_MATCH($.Summary,", Regex.Escape(summary), ") = true");
        if (cursor && query.Before is { } before && query.BeforeId is { } id)
            Add(query.IncludeBefore ? "$.OrderKey <=" : "$.OrderKey <", OrderKey(before, id));
        return BsonExpression.Create(expressions.Count > 0 ? string.Join(" AND ", expressions) : "true", parameters.ToArray());

        void Add(string expression, BsonValue value, string suffix = "")
        {
            expressions.Add(expression + " @" + parameters.Count + suffix);
            parameters.Add(value);
        }
    }
}
