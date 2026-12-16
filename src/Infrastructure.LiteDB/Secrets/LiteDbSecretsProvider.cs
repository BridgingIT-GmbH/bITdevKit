// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.LiteDb;

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using BridgingIT.DevKit.Common;
using static LiteDbSecretDocuments;

/// <summary>Persists managed versions and current metadata through a single registered LiteDB owner.</summary>
/// <remarks>The host must acknowledge the LiteDB prerelease and use disposable data.</remarks>
/// <example><code>services.AddSecrets(s => s.WithLiteDb());</code></example>
public sealed class LiteDbSecretsProvider : IManagedSecretRepository
{
    private static readonly ActivitySource Diagnostics = new("BridgingIT.DevKit.LiteDb.Secrets");
    private readonly LiteDbFeatureDatabase database;
    private readonly string filename;
    private readonly string names;
    private readonly string versions;
    private readonly int maxRows;
    private readonly HmacContinuationTokenProtector cursors = new(RandomNumberGenerator.GetBytes(32));
    private volatile bool initialized;

    /// <summary>Uses the registered owner's feature namespace and file location for non-creating health probes.</summary>
    /// <example><code>var repository = new LiteDbSecretsProvider(feature, registration.Connection.Filename);</code></example>
    public LiteDbSecretsProvider(LiteDbFeatureDatabase database, string filename)
    {
        this.database = database ?? throw new ArgumentNullException(nameof(database));
        this.filename = filename;
        var options = database.Options;
        this.names = options.CollectionPrefix + "_names";
        this.versions = options.CollectionPrefix + "_versions";
        this.maxRows = options.MaxMaterializedRows;
    }

    /// <summary>Creates native metadata and version indexes during startup or the first regular operation.</summary>
    /// <example><code>await repository.InitializeAsync(token);</code></example>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (this.initialized)
        {
            return;
        }

        await this.database.ExecuteNativeAsync(db =>
        {
            var names = this.Names(db);
            names.EnsureIndex("NormalizedName", "$.NormalizedName", true);
            names.EnsureIndex("PageKey", "$.PageKey", true);
            names.EnsureIndex("ExpiryKey", "$.ExpiryKey");
            names.EnsureIndex("RecoveryKey", "$.RecoveryKey");
            this.Versions(db).EnsureIndex("KeyIndex", "$.KeyIndex");
            return true;
        }, cancellationToken).ConfigureAwait(false);
        this.initialized = true;
    }

    /// <inheritdoc />
    /// <example><code>var health = await repository.CheckHealthAsync(token);</code></example>
    public async Task<Result> CheckHealthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (this.filename is ":memory:" or ":temp:" ? !this.initialized : !File.Exists(this.filename))
        {
            return SecretFailure.Of("SecretUnavailable");
        }

        try
        {
            var ready = await this.database.InspectAsync(db =>
            {
                if (!db.CollectionExists(this.names) || !db.CollectionExists(this.versions))
                {
                    return false;
                }

                using var reader = db.Execute("SELECT $ FROM $indexes");
                var required = new HashSet<string> { "NormalizedName", "PageKey", "ExpiryKey", "RecoveryKey", "KeyIndex" };
                while (reader.Read())
                {
                    var row = reader.Current.AsDocument;
                    var index = row["name"].AsString;
                    if (row["collection"].AsString == (index == "KeyIndex" ? this.versions : this.names) &&
                        row["expression"].AsString == "$." + index &&
                        (index is not ("NormalizedName" or "PageKey") || row["unique"].AsBoolean))
                    {
                        required.Remove(index);
                    }
                }

                return required.Count == 0;
            }, cancellationToken).ConfigureAwait(false);
            return ready ? Result.Success() : SecretFailure.Of("SecretUnavailable");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return SecretFailure.Of("SecretUnavailable");
        }
    }

    /// <inheritdoc />
    /// <example><code>var current = await repository.GetInfoAsync("SHIPPING", token);</code></example>
    public Task<Result<SecretInfo>> GetInfoAsync(string normalizedName, CancellationToken cancellationToken) =>
        this.ExecuteAsync<SecretInfo>(db => this.FindName(db, normalizedName) is { } row
            ? Info(row) : SecretFailure.Of<SecretInfo>("SecretMissing"), cancellationToken);

    /// <inheritdoc />
    /// <example><code>var saved = await repository.ReadAsync("SHIPPING", "2", token);</code></example>
    public Task<Result<StoredSecret>> ReadAsync(string normalizedName, string version, CancellationToken cancellationToken) =>
        this.ExecuteAsync<StoredSecret>(db =>
        {
            var name = this.FindName(db, normalizedName);
            if (name == null)
            {
                return SecretFailure.Of<StoredSecret>("SecretMissing");
            }

            var number = name["Version"].AsInt64;
            if (version != null && (!long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < 1))
            {
                return SecretFailure.Of<StoredSecret>("SecretMissing");
            }

            var row = this.FindVersion(db, name["_id"].AsInt64, number);
            return row == null ? SecretFailure.Of<StoredSecret>("SecretMissing") : Stored(name, row);
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var page = await repository.ListAsync(new("ship-"), token);</code></example>
    public Task<Result<SecretPage>> ListAsync(SecretQuery query, CancellationToken cancellationToken) =>
        this.ExecuteAsync<SecretPage>(db =>
        {
            var size = this.PageSize(query.PageSize);
            var prefix = SecretNames.Normalize(query.Prefix ?? string.Empty);
            var purpose = $"lite-secrets/names/{query.Deleted}/{prefix}";
            var after = this.Decode(query.ContinuationToken, purpose);
            var lower = PageKey(after ?? prefix, query.Deleted);
            var upper = PrefixEnd(PageKey(prefix, query.Deleted));
            var range = BsonExpression.Create(after == null
                ? "$.PageKey >= @0 AND $.PageKey < @1"
                : "$.PageKey > @0 AND $.PageKey < @1", lower, upper);
            var rows = Select(this.Names(db).Query().Where(range).OrderBy("$.PageKey").Limit(size + 1));
            var next = rows.Count > size ? this.Encode(SecretNames.Normalize(rows[size - 1]["Name"].AsString), purpose) : null;
            return new SecretPage(rows.Take(size).Select(row => Info(row)).ToArray(), next);
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var versions = await repository.ListVersionsAsync("SHIPPING", new(), token);</code></example>
    public Task<Result<SecretPage>> ListVersionsAsync(string normalizedName, SecretQuery query, CancellationToken cancellationToken) =>
        this.ExecuteAsync<SecretPage>(db =>
        {
            var name = this.FindName(db, normalizedName);
            if (name == null)
            {
                return SecretFailure.Of<SecretPage>("SecretMissing");
            }

            var size = this.PageSize(query.PageSize);
            var id = name["_id"].AsInt64;
            var purpose = $"lite-secrets/history/{id}/{normalizedName}/{query.Deleted}/{query.Prefix}";
            var after = this.Decode(query.ContinuationToken, purpose);
            var range = BsonExpression.Create("$._id > @0 AND $._id < @1", VersionKey(id, 0), after ?? VersionKey(id, long.MaxValue));
            var rows = Select(this.Versions(db).Query().Where(range).OrderBy("$._id", -1)
                .Select(VersionProjection).Limit(size + 1));
            var next = rows.Count > size ? this.Encode(rows[size - 1]["_id"].AsString, purpose) : null;
            return new SecretPage(rows.Take(size).Select(row => Info(name, row)).ToArray(), next);
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>await repository.CommitAsync(info, revision, version, 5, token);</code></example>
    public async Task<Result> CommitAsync(SecretInfo info, string expectedRevision, StoredSecret newVersion, int versionLimit, CancellationToken cancellationToken) =>
        await this.ExecuteAsync<bool>(db =>
        {
            var names = this.Names(db);
            var previous = this.FindName(db, SecretNames.Normalize(info.Name));
            if (previous?["Revision"].AsString != expectedRevision || (previous == null && newVersion == null))
            {
                return SecretFailure.Of<bool>("SecretConflict");
            }

            var id = previous == null ? names.Insert(Name(info)).AsInt64 : previous["_id"].AsInt64;
            if (previous == null)
            {
                RecordMutation("insert", 1);
            }

            if (previous != null || info.ExpiresAt.HasValue)
            {
                if (!names.Update(Name(info, id)))
                {
                    throw new InvalidDataException();
                }

                RecordMutation("update", 1);
            }

            if (newVersion != null)
            {
                var versions = this.Versions(db);
                var row = Version(id, newVersion);
                versions.Insert(row);
                RecordMutation("insert", 1);
                var lastPruned = row["Version"].AsInt64 - Math.Max(1, versionLimit);
                if (lastPruned > 0)
                {
                    RecordMutation("prune", versions.DeleteMany(VersionRange(id, lastPruned)));
                }
            }

            return true;
        }, cancellationToken, write: true).ConfigureAwait(false);

    /// <inheritdoc />
    /// <example><code>var summary = await repository.GetEncryptionSummaryAsync(token);</code></example>
    public Task<Result<SecretEncryptionSummary>> GetEncryptionSummaryAsync(CancellationToken cancellationToken) =>
        this.ExecuteAsync<SecretEncryptionSummary>(db =>
        {
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            var plaintext = 0L;
            var query = this.Versions(db).Query().OrderBy("$.KeyIndex").Select("{ KeyId: $.KeyId }");
            foreach (var row in query.ToEnumerable())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row["KeyId"].AsString is { } key)
                {
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
                else
                {
                    plaintext++;
                }
            }

            return new SecretEncryptionSummary(false, plaintext, counts);
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var batch = await repository.ReadBatchAsync(null, 100, token);</code></example>
    public Task<Result<StoredSecretPage>> ReadBatchAsync(string continuationToken, int size, CancellationToken cancellationToken) =>
        this.ExecuteAsync<StoredSecretPage>(db =>
        {
            const string purpose = "lite-secrets/migration";
            size = this.PageSize(size);
            var after = this.Decode(continuationToken, purpose) ?? VersionKey(0, 0);
            var range = BsonExpression.Create("$._id > @0 AND $._id <= @1", after, VersionKey(long.MaxValue, long.MaxValue));
            var rows = Select(this.Versions(db).Query().Where(range).OrderBy("$._id").Limit(size + 1));
            if (rows.Count == 0)
            {
                return new StoredSecretPage([]);
            }

            var ids = rows.Take(size).Select(row => row["SecretId"]).Distinct().ToArray();
            var names = Select(this.Names(db).Query().Where(Query.In("_id", ids)).Limit(ids.Length))
                .ToDictionary(row => row["_id"].AsInt64);
            var items = rows.Take(size).Select(row => Stored(names[row["SecretId"].AsInt64], row)).ToArray();
            var next = rows.Count > size ? this.Encode(rows[size - 1]["_id"].AsString, purpose) : null;
            return new StoredSecretPage(items, next);
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>await repository.ReplacePayloadAsync(previous, protectedVersion, token);</code></example>
    public async Task<Result> ReplacePayloadAsync(StoredSecret previous, StoredSecret replacement, CancellationToken cancellationToken) =>
        await this.ExecuteAsync<bool>(db =>
        {
            var name = this.FindName(db, SecretNames.Normalize(previous.Info.Name));
            if (name == null || name["Revision"].AsString != previous.Info.Revision)
            {
                return SecretFailure.Of<bool>("SecretConflict");
            }

            var row = this.FindVersion(db, name["_id"].AsInt64, long.Parse(previous.Info.Version, CultureInfo.InvariantCulture));
            if (row == null || row["KeyId"].AsString != previous.KeyId || row["Encrypted"].AsBoolean != previous.Encrypted ||
                !CryptographicOperations.FixedTimeEquals(row["Payload"].AsBinary, previous.GetPayload()))
            {
                return SecretFailure.Of<bool>("SecretConflict");
            }

            SetPayload(row, replacement);
            if (!this.Versions(db).Update(row))
            {
                throw new InvalidDataException();
            }

            RecordMutation("update", 1);
            return true;
        }, cancellationToken, write: true).ConfigureAwait(false);

    /// <summary>Seeks current metadata by expiration time, with the secret ID breaking ties.</summary>
    /// <example><code>var upcoming = await repository.ListExpiringAsync(now, now.AddDays(7), 100, token);</code></example>
    public Task<Result<SecretPage>> ListExpiringAsync(DateTimeOffset from, DateTimeOffset until, int size, CancellationToken cancellationToken = default) =>
        this.ExecuteAsync<SecretPage>(db =>
        {
            var range = BsonExpression.Create("$.ExpiryKey >= @0 AND $.ExpiryKey < @1", Deadline(from, 0), Deadline(until, 0));
            var rows = Select(this.Names(db).Query().Where(range).OrderBy("$.ExpiryKey").Limit(this.PageSize(size)));
            return new SecretPage(rows.Select(row => Info(row)).ToArray());
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var removed = await repository.SweepAsync(clock.GetUtcNow(), 100, token);</code></example>
    public Task<Result<SecretSweep>> SweepAsync(DateTimeOffset now, int size, CancellationToken cancellationToken) =>
        this.ExecuteAsync<SecretSweep>(db =>
        {
            var names = this.Names(db);
            var range = BsonExpression.Create("$.RecoveryKey > @0 AND $.RecoveryKey <= @1", Deadline(DateTimeOffset.MinValue, 0), Deadline(now, long.MaxValue));
            var candidates = Select(names.Query().Where(range).OrderBy("$.RecoveryKey").Limit(this.PageSize(size)));
            var removed = 0;
            var versions = 0;
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = candidate["_id"].AsInt64;
                var current = names.FindById(id);
                if (current == null || current["Revision"] != candidate["Revision"] || current["DeletedAt"].IsNull ||
                    current["RecoverUntil"].IsNull || current["RecoverUntil"].AsInt64 > now.UtcTicks)
                {
                    continue;
                }

                versions += this.Versions(db).DeleteMany(VersionRange(id, long.MaxValue));
                if (!names.Delete(id))
                {
                    throw new InvalidDataException();
                }

                removed++;
            }

            return new SecretSweep(removed, versions, candidates.Count - removed);
        }, cancellationToken, write: true);

    private async Task<Result<T>> ExecuteAsync<T>(Func<LiteDatabase, Result<T>> command, CancellationToken token, bool write = false)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await this.InitializeAsync(token).ConfigureAwait(false);
            return write
                ? await this.database.ExecuteNativeAsync(command, token).ConfigureAwait(false)
                : await this.database.InspectAsync(command, token).ConfigureAwait(false);
        }
        catch (InvalidCursorException)
        {
            return SecretFailure.Of<T>("SecretInvalidCursor");
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return SecretFailure.Of<T>("SecretUnavailable");
        }
    }

    private ILiteCollection<BsonDocument> Names(LiteDatabase db) => db.GetCollection<BsonDocument>(this.names, BsonAutoId.Int64);

    private ILiteCollection<BsonDocument> Versions(LiteDatabase db) => db.GetCollection<BsonDocument>(this.versions);

    private BsonDocument FindName(LiteDatabase db, string normalizedName) =>
        Select(this.Names(db).Query().Where(Query.EQ("NormalizedName", NameKey(normalizedName))).Limit(1)).SingleOrDefault();

    private BsonDocument FindVersion(LiteDatabase db, long id, long number) =>
        Select(this.Versions(db).Query().Where(Query.EQ("_id", VersionKey(id, number))).Limit(1)).SingleOrDefault();

    private static BsonExpression VersionRange(long id, long through) =>
        BsonExpression.Create("$._id > @0 AND $._id <= @1", VersionKey(id, 0), VersionKey(id, through));

    private int PageSize(int requested) => Math.Clamp(requested, 1, Math.Min(1000, this.maxRows - 1));

    private static byte[] PrefixEnd(byte[] prefix)
    {
        var index = prefix.Length - 1;
        while (prefix[index] == byte.MaxValue)
        {
            index--;
        }

        prefix[index]++;
        return prefix[..(index + 1)];
    }

    private string Encode(string value, string purpose) => OpaqueContinuationTokenCodec.Serialize(value, purpose, this.cursors);

    private string Decode(string token, string purpose)
    {
        if (token == null)
        {
            return null;
        }

        if (token.Length > 8192)
        {
            throw new InvalidCursorException();
        }

        try
        {
            return OpaqueContinuationTokenCodec.Deserialize<string>(token, purpose, this.cursors);
        }
        catch (FormatException)
        {
            throw new InvalidCursorException();
        }
    }

    private static List<BsonDocument> Select(ILiteQueryableResult<BsonDocument> query)
    {
        using var activity = Diagnostics.StartActivity("query");
        var rows = query.ToList();
        if (activity?.IsAllDataRequested == true)
        {
            // Explain only when sampled. Never publish predicate values, names or payloads.
            var plan = query.GetPlan();
            var index = plan["index"].AsDocument;
            activity.SetTag("index", index["name"].AsString);
            activity.SetTag("access", index["mode"].AsString.Split('(')[0].Trim());
            activity.SetTag("fields", plan["lookup"].AsDocument["fields"].ToString());
            activity.SetTag("rows", rows.Count);
        }

        return rows;
    }

    private static void RecordMutation(string operation, int rows)
    {
        using var activity = Diagnostics.StartActivity(operation);
        activity?.SetTag("rows", rows);
    }

    private sealed class InvalidCursorException : Exception;
}
