// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.LiteDb;

using System.Globalization;
using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Common;

/// <summary>Implements local fenced state using the existing native database owner and two collections.</summary>
/// <example><code>var rows = await provider.ReadStatesAsync(query, token);</code></example>
public sealed partial class LiteDbMetricsStorageProvider
{
    /// <inheritdoc />
    public MetricsStorageCapabilities Capabilities { get; } = new("local-file", false, false);

    /// <inheritdoc />
    public Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Result<long>.Success(this.clock.GetUtcNow().ToUnixTimeMilliseconds()));
    }

    /// <inheritdoc />
    public Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default) => this.ReadAsync(db =>
    {
        if (!MetricsStorageIdentity.IsKey(key)) return Result<MetricsStorageState>.Failure("invalid-state-key");
        if (key == MetricsStorageIdentity.GlobalStateId && this.State(db) is null && (db.GetCollection<BsonDocument>(this.StateName).FindById("current") is not null
            || db.GetCollection<BsonDocument>(this.RecordsName).Query().Select("{ _id: $._id }").Limit(1).FirstOrDefault() is not null))
            return Result<MetricsStorageState>.Failure("unsupported-metrics-schema");
        return Result<MetricsStorageState>.Success(this.State(db, key));
    }, cancellationToken);

    /// <inheritdoc />
    public Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default) => this.WriteAsync(db =>
    {
        if (!MetricsStorageIdentity.IsValidState(next, this.policies)) return Result<bool>.Failure("invalid-state");
        var previous = this.State(db, next.Id);
        if (expectedVersion is null ? previous is not null : previous?.ConcurrencyVersion != expectedVersion) return Result<bool>.Success(false);
        if (next.Kind == MetricsStorageStateKind.Global)
        {
            var records = db.GetCollection<BsonDocument>(this.RecordsName);
            foreach (var name in new[] { "HistoryIndex", "SourceIndex", "ExpiryIndex", "GenerationIndex", "NodeCheckpointIndex", "RunCheckpointIndex", "ResourceCheckpointIndex", "OwnershipCheckpointIndex" }) records.EnsureIndex(name, "$." + name);
            var states = db.GetCollection<BsonDocument>(this.StateName);
            foreach (var name in new[] { "CatalogIndex", "NodeCatalogIndex", "FeatureCatalogIndex", "MetadataExpiryIndex" }) states.EnsureIndex(name, "$." + name);
        }

        this.SaveState(db, next);
        return Result<bool>.Success(true);
    }, cancellationToken);

    /// <inheritdoc />
    public Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default) => this.ReadAsync(db =>
    {
        if (!MetricsStorageIdentity.IsValidQuery(query, this.policies)) return Result<MetricsStorageStatePage>.Failure("invalid-query");
        var cursor = MetricsStorageIdentity.DecodeStateCursor(query);
        var index = query.NodeId is not null ? "NodeCatalogIndex" : query.Feature is not null ? "FeatureCatalogIndex" : "CatalogIndex";
        var prefix = ((int)query.Kind).ToString("x2", CultureInfo.InvariantCulture);
        if (query.NodeId is not null) prefix += MetricsStorageIdentity.Hash("node", query.NodeId);
        if (query.Feature is not null) prefix += MetricsStorageIdentity.Hash("feature", query.Feature);
        var lower = cursor is null ? prefix : prefix + Encode(cursor.CatalogKey) + cursor.Id;
        var rows = db.GetCollection<BsonDocument>(this.StateName);
        var headers = rows.Query().Where(BsonExpression.Create("$." + index + " > @0 AND $." + index + " < @1", lower, PrefixUpperBound(prefix))).OrderBy("$." + index)
            .Select("{ _id: $._id, CatalogKey: $.CatalogKey, MetadataExpiresAt: $.MetadataExpiresAt, MetadataBytes: $.MetadataBytes }").Limit(query.Take + 1).ToList();
        var admitted = new List<MetricsStorageState>(); long bytes = 0; var examined = 0; BsonDocument last = null;
        foreach (var header in headers.Take(query.Take))
        {
            var charge = MetricsStorageRecord.HeaderBytes + (header["MetadataBytes"].AsInt32 * 2L);
            if (header["MetadataExpiresAt"].AsInt64 > query.Now && bytes + charge > this.policies.ReadPageBytes) break;
            last = header; examined++;
            if (header["MetadataExpiresAt"].AsInt64 > query.Now)
            {
                var value = this.State(db, header["_id"].AsString);
                if (value is not null && value.MetadataExpiresAt > query.Now) { admitted.Add(value); bytes += charge; }
            }
        }

        var next = last is null ? null : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new MetricsStateCursor(MetricsStorageIdentity.StateBinding(query), last["CatalogKey"].AsString, last["_id"].AsString)));
        return Result<MetricsStorageStatePage>.Success(new(admitted, next, headers.Count > examined, examined));
    }, cancellationToken);

    private MetricsStorageState State(LiteDatabase db, string key = null)
    {
        var row = db.GetCollection<BsonDocument>(this.StateName).FindById(key ?? MetricsStorageIdentity.GlobalStateId);
        return row is null ? null : JsonSerializer.Deserialize<MetricsStorageState>(row["Payload"].AsString);
    }

    private void SaveState(LiteDatabase db, MetricsStorageState state)
    {
        var kind = ((int)state.Kind).ToString("x2", CultureInfo.InvariantCulture);
        var suffix = Encode(state.CatalogKey) + state.Id;
        db.GetCollection<BsonDocument>(this.StateName).Upsert(new BsonDocument
        {
            ["_id"] = state.Id, ["Kind"] = (int)state.Kind, ["NodeKey"] = state.NodeKey, ["Feature"] = state.Feature,
            ["CatalogKey"] = state.CatalogKey, ["MetadataBytes"] = state.MetadataBytes, ["MetadataExpiresAt"] = state.MetadataExpiresAt,
            ["CatalogIndex"] = kind + suffix, ["NodeCatalogIndex"] = kind + state.NodeKey + suffix,
            ["FeatureCatalogIndex"] = kind + MetricsStorageIdentity.Hash("feature", state.Feature) + suffix,
            ["MetadataExpiryIndex"] = Ordered(state.MetadataExpiresAt) + state.Id, ["Payload"] = JsonSerializer.Serialize(state)
        });
    }

    private void ReferenceMetadata(LiteDatabase db, MetricsStorageState writer, long referencedUntil, long now,
        IEnumerable<(MetricsStorageState Lease, long ExpiresAt, bool Complete)> references)
    {
        this.SaveState(db, writer with { ReferencedExpiresAt = referencedUntil, LastSeenAt = now,
            KeepUntil = checked(now + (long)this.policies.Retention.TotalMilliseconds), ConcurrencyVersion = Guid.NewGuid() });
        foreach (var reference in references)
        {
            var lease = reference.Lease;
            this.SaveState(db, lease with { ReferencedExpiresAt = Math.Max(lease.ReferencedExpiresAt, reference.ExpiresAt),
                CompletedRequestId = reference.Complete ? lease.PendingRequestId : lease.CompletedRequestId, CompletedRequestAt = reference.Complete ? now : lease.CompletedRequestAt,
                PendingRequestId = reference.Complete ? null : lease.PendingRequestId, RequestedAt = reference.Complete ? null : lease.RequestedAt,
                RequestExpiresAt = reference.Complete ? null : lease.RequestExpiresAt, ConcurrencyVersion = Guid.NewGuid() });
        }
    }

    private int SweepMetadata(LiteDatabase db, long now, int take, out bool more)
    {
        var rows = db.GetCollection<BsonDocument>(this.StateName);
        var candidates = rows.Query().Where(BsonExpression.Create("$.MetadataExpiryIndex < @0", PrefixUpperBound(Ordered(now)))).OrderBy("$.MetadataExpiryIndex")
            .Select("{ _id: $._id }").Limit(take + 1).ToList();
        var deleted = 0;
        foreach (var header in candidates.Take(take))
        {
            var current = this.State(db, header["_id"].AsString);
            if (current is not null && current.Kind != MetricsStorageStateKind.Global && current.MetadataExpiresAt <= now && rows.Delete(header["_id"])) deleted++;
        }

        more = candidates.Count > take;
        return deleted;
    }

    private static string Encode(string value) => Convert.ToHexStringLower(Encoding.UTF8.GetBytes(value));

    private static string CheckpointPrefix(MetricsStorageRecord record) => Generation(record.Generation) + "01" + MetricsStorageIdentity.Hash(record.SourceKey);
}
