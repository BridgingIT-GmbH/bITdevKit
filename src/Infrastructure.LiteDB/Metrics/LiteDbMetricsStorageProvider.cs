// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.LiteDb;

using System.Globalization;
using System.Text.Json;
using BridgingIT.DevKit.Common;

/// <summary>Stores metrics with native scalar range indexes and owned synchronous transactions.</summary>
/// <param name="database">The registered feature database.</param>
/// <param name="options">The configured command limits.</param>
/// <param name="timeProvider">The expiration clock.</param>
/// <example><code>services.AddMetricsStorage().WithLiteDbProvider();</code></example>
public sealed partial class LiteDbMetricsStorageProvider(LiteDbFeatureDatabase database, MetricsStorageOptions options, TimeProvider timeProvider = null) : IMetricsStorageProvider, IMetricsStorageStateStore
{
    private readonly MetricsStorageOptions policies = options.Freeze();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private string RecordsName => database.Options.CollectionPrefix + "_records";
    private string StateName => database.Options.CollectionPrefix + "_state";

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default) =>
        new MetricsStorageProtocol(this, this.policies).OpenAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default) =>
        this.WriteAsync(db =>
        {
            var state = this.State(db);
            var writer = this.State(db, MetricsStorageIdentity.RunStateId(batch.WriterRunId));
            var now = this.clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (state?.Generation != batch.Generation || writer?.Generation != batch.Generation || batch.WriterToken == Guid.Empty || writer.Token != batch.WriterToken || writer.LeaseExpiresAt <= now) return Result<MetricsStorageWriteResult>.Failure("stale-fence");
            if (batch.Records.Count > this.policies.BatchSize || batch.Records.Sum(r => r.AccountedBytes) > this.policies.BatchBytes || batch.Records.Any(r => !MetricsStorageIdentity.IsValid(r, options) || r.Generation != batch.Generation || r.WriterRunId != batch.WriterRunId || r.CollectedByNodeId != writer.NodeId)) return Result<MetricsStorageWriteResult>.Failure("invalid-batch");
            var rows = db.GetCollection<BsonDocument>(this.RecordsName);
            // This synchronous callback owns one native transaction, so resource authority is stable throughout the batch.
            var leases = new Dictionary<string, MetricsStorageState>(StringComparer.Ordinal);
            var references = new Dictionary<string, (MetricsStorageState Lease, long ExpiresAt, bool Complete)>(StringComparer.Ordinal);
            var referencedUntil = writer.ReferencedExpiresAt;
            var accepted = 0; var duplicates = 0; var expired = 0; var rejected = 0;
            foreach (var record in batch.Records)
            {
                if (record.ExpiresAt <= now) { expired++; continue; }

                var lease = (MetricsStorageState)null;
                if (record.OwnershipKind == MetricsOwnershipKind.SharedResource && !leases.TryGetValue(record.ResourceId, out lease))
                {
                    lease = this.State(db, MetricsStorageIdentity.ResourceStateId(record.ResourceId));
                    leases[record.ResourceId] = lease;
                }

                if (record.OwnershipKind == MetricsOwnershipKind.SharedResource && (lease?.Generation != record.Generation || lease.WriterRunId != record.WriterRunId
                    || lease.Token != record.ResourceLeaseToken || lease.Fence != record.ResourceLeaseFence || lease.LeaseExpiresAt <= now)) { rejected++; continue; }

                var previous = rows.FindById(record.Id);
                if (previous is not null)
                {
                    if (record.Kind == MetricsStorageRecordKind.History) { duplicates++; continue; }

                    if (previous["WriterRunId"].AsString == record.WriterRunId.ToString("N") && previous["CaptureSequence"].AsInt64 >= record.CaptureSequence) { rejected++; continue; }
                }

                rows.Upsert(Pack(record)); accepted++;
                referencedUntil = Math.Max(referencedUntil, record.ExpiresAt);
                if (lease is not null)
                {
                    references.TryGetValue(record.ResourceId, out var reference);
                    // The record completing a request need not have the largest reference expiry.
                    var completed = record.CollectionRequestId is { } pending && pending == lease.PendingRequestId && lease.RequestExpiresAt > now;
                    references[record.ResourceId] = (lease, Math.Max(reference.ExpiresAt, record.ExpiresAt), reference.Complete || completed);
                }
            }

            if (accepted > 0) this.ReferenceMetadata(db, writer, referencedUntil, now, references.Values);
            return Result<MetricsStorageWriteResult>.Success(new(accepted, duplicates, expired, rejected));
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default) =>
        this.ReadAsync(db =>
        {
            if (!this.Valid(db, query.Generation, query.Take) || !MetricsStorageIdentity.IsValidQuery(query, this.policies)) return Result<MetricsStoragePage>.Failure("invalid-query");
            var binding = MetricsStorageIdentity.CheckpointBinding(query);
            var cursor = MetricsStorageIdentity.DecodeCursor(query.Cursor, binding);
            var prefix = Generation(query.Generation) + "01" + MetricsStorageIdentity.Hash(query.SourceKey);
            var index = "SourceIndex";
            if (query.RunId is { } run)
            {
                if (query.NodeId is not null && this.State(db, MetricsStorageIdentity.RunStateId(run))?.NodeId != query.NodeId)
                    return Result<MetricsStoragePage>.Success(new([], null, false, 0));
                index = "RunCheckpointIndex"; prefix += run.ToString("N");
            }
            else if (query.NodeId is not null) { index = "NodeCheckpointIndex"; prefix += MetricsStorageIdentity.Hash("node", query.NodeId); }
            else if (query.ResourceId is not null) { index = "ResourceCheckpointIndex"; prefix += query.ResourceId; }
            else if (query.OwnershipKind is { } ownership) { index = "OwnershipCheckpointIndex"; prefix += ((int)ownership).ToString("x2", CultureInfo.InvariantCulture); }

            var lower = cursor is null ? prefix : prefix + cursor.StreamKey + cursor.Id;
            return Result<MetricsStoragePage>.Success(this.Page(db, index, lower, PrefixUpperBound(prefix), query.Take, query.Now, query.RemainingBytes, binding));
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default) =>
        this.ReadAsync(db =>
        {
            if (!this.Valid(db, query.Generation, query.Take) || !MetricsStorageIdentity.IsKey(query.StreamKey) || query.From > query.To) return Result<MetricsStoragePage>.Failure("invalid-query");
            var binding = MetricsStorageIdentity.Binding(query.Generation, query.StreamKey, query.From, query.To);
            var cursor = MetricsStorageIdentity.DecodeCursor(query.Cursor, binding);
            var prefix = Generation(query.Generation) + "02" + query.StreamKey;
            var lower = cursor is not null ? prefix + ReverseTime(cursor.ObservedAt) + ReverseId(cursor.Id) : query.To is { } to ? prefix + ReverseTime(to) : prefix;
            var upper = query.From is { } from ? PrefixUpperBound(prefix + ReverseTime(from)) : PrefixUpperBound(prefix);
            return Result<MetricsStoragePage>.Success(this.Page(db, "HistoryIndex", lower, upper, query.Take, query.Now, query.RemainingBytes, binding));
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default) =>
        new MetricsStorageProtocol(this, this.policies).ClearAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default) =>
        this.WriteAsync(db =>
        {
            if (this.State(db)?.Generation != request.Generation || request.Take < 1 || request.Take > this.policies.SweepBatchSize) return Result<MetricsStorageSweepResult>.Failure("invalid-query");
            var metadataDeleted = this.SweepMetadata(db, request.Now, Math.Max(1, request.Take / 4), out var metadataMore);
            var recordTake = request.Take - metadataDeleted;
            var rows = db.GetCollection<BsonDocument>(this.RecordsName);
            var index = request.Retired ? "GenerationIndex" : "ExpiryIndex";
            var upper = request.Retired ? Generation(request.Generation) : PrefixUpperBound(Ordered(request.Now));
            var candidates = rows.Query().Where(BsonExpression.Create("$." + index + " < @0", upper)).OrderBy("$." + index)
                .Select(BsonExpression.Create("{ _id: $._id }")).Limit(recordTake + 1).ToList();
            var deleted = 0;
            foreach (var candidate in candidates.Take(recordTake))
            {
                var current = rows.FindById(candidate["_id"]);
                if (current is not null && (request.Retired ? current["Generation"].AsInt64 < request.Generation : current["ExpiresAt"].AsInt64 <= request.Now))
                    if (rows.Delete(candidate["_id"])) deleted++;
            }

            return Result<MetricsStorageSweepResult>.Success(new(deleted, candidates.Count > recordTake || metadataMore, metadataDeleted));
        }, cancellationToken);

    private MetricsStoragePage Page(LiteDatabase db, string index, string lower, string upper, int take, long now, long remainingBytes, string binding)
    {
        var rows = db.GetCollection<BsonDocument>(this.RecordsName);
        var candidates = rows.Query().Where(BsonExpression.Create("$." + index + " > @0 AND $." + index + " < @1", lower, upper)).OrderBy("$." + index)
            .Select(BsonExpression.Create("{ _id: $._id, StreamKey: $.StreamKey, ObservedAt: $.ObservedAt, ExpiresAt: $.ExpiresAt, PayloadBytes: $.PayloadBytes }")).Limit(take + 1).ToList();
        var records = new List<MetricsStorageRecord>(); var examined = 0; long bytes = 0; BsonDocument last = null;
        var budgetLimited = false;
        foreach (var header in candidates.Take(take))
        {
            var charge = MetricsStorageRecord.HeaderBytes + (header["PayloadBytes"].AsInt32 * 2L);
            if (header["ExpiresAt"].AsInt64 > now && bytes + charge > this.policies.ReadPageBytes) break;
            if (header["ExpiresAt"].AsInt64 > now && bytes + charge > remainingBytes)
            {
                budgetLimited = true;
                break;
            }

            examined++; last = header;
            if (header["ExpiresAt"].AsInt64 > now)
            {
                var row = rows.FindById(header["_id"]);
                if (row is not null && row["ExpiresAt"].AsInt64 > now) { records.Add(Unpack(row)); bytes += charge; }
            }
        }

        var cursor = last is null ? null : MetricsStorageIdentity.EncodeCursor(binding, new() { Id = last["_id"].AsString, StreamKey = last["StreamKey"].AsString, ObservedAt = last["ObservedAt"].AsInt64 });
        return new(records.ToArray(), cursor, candidates.Count > examined, examined) { BudgetLimited = budgetLimited };
    }

    private bool Valid(LiteDatabase db, long generation, int take) => take > 0 && take <= this.policies.ReadPageSize && this.State(db)?.Generation == generation;
    private Task<Result<T>> WriteAsync<T>(Func<LiteDatabase, Result<T>> action, CancellationToken token) => GuardAsync(() => database.ExecuteNativeAsync(action, token));
    private Task<Result<T>> ReadAsync<T>(Func<LiteDatabase, Result<T>> action, CancellationToken token) => GuardAsync(() => database.InspectAsync(action, token));
    private static async Task<Result<T>> GuardAsync<T>(Func<Task<Result<T>>> action)
    {
        try { return await action().ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException) { return Result<T>.Failure("metrics-storage-unavailable"); }
    }

    private static string PrefixUpperBound(string prefix)
    {
        var characters = prefix.ToCharArray();
        for (var index = characters.Length - 1; index >= 0; index--)
        {
            var digit = "0123456789abcdef".IndexOf(characters[index]);
            if (digit < 0) throw new ArgumentException("Invalid native metrics key.");
            if (digit == 15) continue;
            characters[index] = "0123456789abcdef"[digit + 1];
            return new string(characters, 0, index + 1);
        }

        throw new ArgumentException("Native metrics key overflow.");
    }

    private static string Generation(long generation) => ((ulong)generation).ToString("x16", CultureInfo.InvariantCulture);
    private static string Ordered(long value) => (unchecked((ulong)value) ^ 0x8000000000000000UL).ToString("x16", CultureInfo.InvariantCulture);
    private static string ReverseTime(long value) => (~(unchecked((ulong)value) ^ 0x8000000000000000UL)).ToString("x16", CultureInfo.InvariantCulture);
    private static string ReverseId(string id) => string.Create(id.Length, id, static (span, value) => { for (var index = 0; index < span.Length; index++) span[index] = "fedcba9876543210"["0123456789abcdef".IndexOf(value[index])]; });

    private static BsonDocument Pack(MetricsStorageRecord record) => new()
    {
        ["OwnershipKind"] = (int)record.OwnershipKind,
        ["OwnerKey"] = record.OwnerKey,
        ["NodeId"] = record.NodeId,
        ["NodeKey"] = record.NodeKey,
        ["RunId"] = record.RunId.ToString("N"),
        ["ResourceId"] = record.ResourceId,
        ["CollectedByNodeId"] = record.CollectedByNodeId,
        ["CollectedByRunId"] = record.CollectedByRunId.ToString("N"),
        ["ResourceLeaseToken"] = record.ResourceLeaseToken.ToString("N"),
        ["ResourceLeaseFence"] = record.ResourceLeaseFence,
        ["CollectionVersion"] = record.CollectionVersion,
        ["CollectionRequestId"] = record.CollectionRequestId is { } valueCollectionRequestId ? new BsonValue(valueCollectionRequestId.ToString("N")) : BsonValue.Null,
        ["_id"] = record.Id,
        ["Id"] = record.Id,
        ["Generation"] = record.Generation,
        ["Kind"] = (int)record.Kind,
        ["SourceKey"] = record.SourceKey,
        ["StreamKey"] = record.StreamKey,
        ["Feature"] = record.Feature,
        ["MetricName"] = record.MetricName,
        ["PhysicalSourceKey"] = record.PhysicalSourceKey,
        ["ClientKey"] = record.ClientKey,
        ["ScopeKind"] = (int)record.ScopeKind,
        ["ScopeKey"] = record.ScopeKey,
        ["ObservedAt"] = record.ObservedAt,
        ["ExpiresAt"] = record.ExpiresAt,
        ["WriterRunId"] = record.WriterRunId.ToString("N"),
        ["CaptureSequence"] = record.CaptureSequence,
        ["PayloadVersion"] = record.PayloadVersion,
        ["PayloadBytes"] = record.PayloadBytes,
        ["PayloadJson"] = record.PayloadJson,
        ["NodeCheckpointIndex"] = record.Kind == MetricsStorageRecordKind.Checkpoint && record.OwnershipKind == MetricsOwnershipKind.NodeRun ? CheckpointPrefix(record) + record.NodeKey + record.StreamKey + record.Id : string.Empty,
        ["RunCheckpointIndex"] = record.Kind == MetricsStorageRecordKind.Checkpoint && record.OwnershipKind == MetricsOwnershipKind.NodeRun ? CheckpointPrefix(record) + record.RunId.ToString("N") + record.StreamKey + record.Id : string.Empty,
        ["ResourceCheckpointIndex"] = record.Kind == MetricsStorageRecordKind.Checkpoint && record.OwnershipKind == MetricsOwnershipKind.SharedResource ? CheckpointPrefix(record) + record.ResourceId + record.StreamKey + record.Id : string.Empty,
        ["OwnershipCheckpointIndex"] = record.Kind == MetricsStorageRecordKind.Checkpoint ? CheckpointPrefix(record) + ((int)record.OwnershipKind).ToString("x2", CultureInfo.InvariantCulture) + record.StreamKey + record.Id : string.Empty,
        ["HistoryIndex"] = Generation(record.Generation) + ((int)record.Kind).ToString("x2", CultureInfo.InvariantCulture) + record.StreamKey + ReverseTime(record.ObservedAt) + ReverseId(record.Id),
        ["SourceIndex"] = Generation(record.Generation) + ((int)record.Kind).ToString("x2", CultureInfo.InvariantCulture) + MetricsStorageIdentity.Hash(record.SourceKey) + record.StreamKey + record.Id,
        ["ExpiryIndex"] = Ordered(record.ExpiresAt) + record.Id,
        ["GenerationIndex"] = Generation(record.Generation) + record.Id
    };

    private static MetricsStorageRecord Unpack(BsonDocument row) => new()
    {
        OwnershipKind = (MetricsOwnershipKind)row["OwnershipKind"].AsInt32,
        OwnerKey = row["OwnerKey"].AsString,
        NodeId = row["NodeId"].AsString,
        NodeKey = row["NodeKey"].AsString,
        RunId = Guid.Parse(row["RunId"].AsString),
        ResourceId = row["ResourceId"].AsString,
        CollectedByNodeId = row["CollectedByNodeId"].AsString,
        CollectedByRunId = Guid.Parse(row["CollectedByRunId"].AsString),
        ResourceLeaseToken = Guid.Parse(row["ResourceLeaseToken"].AsString),
        ResourceLeaseFence = row["ResourceLeaseFence"].AsInt64,
        CollectionVersion = row["CollectionVersion"].AsInt64,
        CollectionRequestId = row["CollectionRequestId"].IsNull ? null : Guid.Parse(row["CollectionRequestId"].AsString),
        Id = row["Id"].AsString,
        Generation = row["Generation"].AsInt64,
        Kind = (MetricsStorageRecordKind)row["Kind"].AsInt32,
        SourceKey = row["SourceKey"].AsString,
        StreamKey = row["StreamKey"].AsString,
        Feature = row["Feature"].AsString,
        MetricName = row["MetricName"].AsString,
        PhysicalSourceKey = row["PhysicalSourceKey"].AsString,
        ClientKey = row["ClientKey"].AsString,
        ScopeKind = (MetricsStorageScopeKind)row["ScopeKind"].AsInt32,
        ScopeKey = row["ScopeKey"].AsString,
        ObservedAt = row["ObservedAt"].AsInt64,
        ExpiresAt = row["ExpiresAt"].AsInt64,
        WriterRunId = Guid.Parse(row["WriterRunId"].AsString),
        CaptureSequence = row["CaptureSequence"].AsInt64,
        PayloadVersion = row["PayloadVersion"].AsInt32,
        PayloadBytes = row["PayloadBytes"].AsInt32,
        PayloadJson = row["PayloadJson"].AsString,
    };
}
