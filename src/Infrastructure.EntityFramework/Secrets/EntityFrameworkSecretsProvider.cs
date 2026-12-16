// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Globalization;
using System.Text.Json;

/// <summary>Implements managed Secrets operations in independent scopes over a host-owned relational context.</summary>
/// <example><code>services.AddSecrets(s => s.WithEntityFramework&lt;AppDbContext&gt;());</code></example>
public sealed partial class EntityFrameworkSecretsProvider<TDbContext>(
    IServiceScopeFactory scopes, SecretsDatabaseGate<TDbContext> gate, bool requiresKeyTable = false) : IManagedSecretRepository, ISecretKeyRepository
    where TDbContext : DbContext, ISecretsContext
{
    private bool Initializing { get; init; }

    private bool CanAccess => this.Initializing ? gate.CanInitialize() : gate.TryEnter();

    /// <inheritdoc />
    /// <example><code>var available = repository.CheckReady().IsSuccess;</code></example>
    public Result CheckReady() => this.CanAccess
        ? Result.Success() : SecretFailure.Of("SecretsNotReady");

    /// <inheritdoc />
    /// <example><code>var health = await repository.CheckHealthAsync(token);</code></example>
    public async Task<Result> CheckHealthAsync(CancellationToken cancellationToken) =>
        await this.InScopeAsync<bool>(async db =>
        {
            // Compile one zero-row projection against the required schema, even before the first key is provisioned.
            var schema = from name in db.SecretNames.AsNoTracking()
                         join version in db.SecretVersions.AsNoTracking() on name.SecretId equals version.SecretId
                         select new { name.NormalizedName, name.Revision, version.VersionNumber, version.EncryptionKeyId };
            if (requiresKeyTable)
            {
                await (from data in schema
                       from key in db.SecretEncryptionKeys.AsNoTracking()
                       where false
                       select new { data, key.Id, key.Format, key.KeyId, key.Fingerprint, key.Revision, key.WrappedKey })
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await schema.Where(_ => false).ToListAsync(cancellationToken).ConfigureAwait(false);
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <example><code>var info = await repository.GetInfoAsync("SHIPPING", token);</code></example>
    public Task<Result<SecretInfo>> GetInfoAsync(string normalizedName, CancellationToken cancellationToken) =>
        this.InScopeAsync<SecretInfo>(async db =>
        {
            var name = await db.SecretNames.AsNoTracking()
                .SingleOrDefaultAsync(x => x.NormalizedName == normalizedName, cancellationToken).ConfigureAwait(false);
            return name is null ? SecretFailure.Of<SecretInfo>("SecretMissing") : Metadata(name);
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var result = await repository.ReadAsync("SHIPPING", null, token);</code></example>
    public Task<Result<StoredSecret>> ReadAsync(string normalizedName, string version, CancellationToken cancellationToken) =>
        this.InScopeAsync<StoredSecret>(async db =>
        {
            var query = Versions(db).Where(x => x.Name.NormalizedName == normalizedName);
            if (version is null)
            {
                query = query.Where(x => x.Version.VersionNumber == x.Name.CurrentVersion);
            }
            else if (long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                query = query.Where(x => x.Version.VersionNumber == number);
            }
            else
            {
                return SecretFailure.Of<StoredSecret>("SecretMissing");
            }

            var row = await query.SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            return row is null ? SecretFailure.Of<StoredSecret>("SecretMissing") : ToStored(row);
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var page = await repository.ListAsync(new(Prefix: "shipping-"), token);</code></example>
    public Task<Result<SecretPage>> ListAsync(SecretQuery query, CancellationToken cancellationToken) =>
        this.InScopeAsync<SecretPage>(async db =>
        {
            var prefix = SecretNames.Normalize(query.Prefix ?? string.Empty);
            var binding = $"{db.Database.ProviderName}:names:{query.Deleted}:{prefix}";
            if (!TryCursor(query.ContinuationToken, binding, out var after) ||
                (after is not null && !after.StartsWith(prefix, StringComparison.Ordinal)))
            {
                return SecretFailure.Of<SecretPage>("SecretInvalidCursor");
            }

            var names = FilterNames(db, prefix, after).Where(x => x.DeletedAtUtc.HasValue == query.Deleted);
            var take = Math.Clamp(query.PageSize, 1, 1000);
            var rows = await names.OrderBy(x => x.NormalizedName).Take(take + 1)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var next = rows.Count > take ? Encode(binding, rows[take - 1].NormalizedName) : null;
            return new SecretPage(rows.Take(take).Select(Metadata).ToArray(), next);
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var history = await repository.ListVersionsAsync("SHIPPING", new(), token);</code></example>
    public Task<Result<SecretPage>> ListVersionsAsync(string normalizedName, SecretQuery query, CancellationToken cancellationToken) =>
        this.InScopeAsync<SecretPage>(async db =>
        {
            var binding = $"{db.Database.ProviderName}:versions:{normalizedName}";
            if (!TryCursor(query.ContinuationToken, binding, out var after) ||
                !long.TryParse(after ?? long.MaxValue.ToString(CultureInfo.InvariantCulture), out var before))
            {
                return SecretFailure.Of<SecretPage>("SecretInvalidCursor");
            }

            var take = Math.Clamp(query.PageSize, 1, 1000);
            var rows = await Versions(db)
                .Where(x => x.Name.NormalizedName == normalizedName && x.Version.VersionNumber < before)
                .OrderByDescending(x => x.Version.VersionNumber)
                .Take(take + 1)
                .Select(x => new SecretInfo(x.Name.Name, x.Version.VersionNumber.ToString(), x.Name.Revision,
                    x.Version.IsSecret, x.Version.IsBinary, x.Version.ContentType, x.Version.Description,
                    x.Name.Enabled, x.Version.ExpiresAtUtc, x.Version.CreatedAtUtc, x.Version.UpdatedAtUtc,
                    x.Name.DeletedAtUtc, x.Name.RecoverUntilUtc, x.Name.CurrentVersion == x.Version.VersionNumber))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var next = rows.Count > take ? Encode(binding, rows[take - 1].Version) : null;
            return new SecretPage(rows.Take(take).ToArray(), next);
        }, cancellationToken);

    /// <summary>Seeks current, non-deleted metadata in a half-open expiration range, ordered by deadline then ID.</summary>
    /// <example><code>var upcoming = await repository.ListExpiringAsync(now, now.AddDays(7), 100, token);</code></example>
    public Task<Result<SecretPage>> ListExpiringAsync(DateTimeOffset from, DateTimeOffset until, int size, CancellationToken cancellationToken = default) =>
        this.InScopeAsync<SecretPage>(async db =>
        {
            var rows = await db.SecretNames.AsNoTracking()
                .Where(x => x.DeletedAtUtc == null && x.ExpiresAtUtc >= from && x.ExpiresAtUtc < until)
                .OrderBy(x => x.ExpiresAtUtc).ThenBy(x => x.SecretId)
                .Take(Math.Clamp(size, 1, 1000)).ToListAsync(cancellationToken).ConfigureAwait(false);
            return new SecretPage(rows.Select(Metadata).ToArray());
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var counts = await repository.GetEncryptionSummaryAsync(token);</code></example>
    public Task<Result<SecretEncryptionSummary>> GetEncryptionSummaryAsync(CancellationToken cancellationToken) =>
        this.InScopeAsync<SecretEncryptionSummary>(async db =>
        {
            var groups = await db.SecretVersions.AsNoTracking()
                .GroupBy(x => x.EncryptionKeyId).Select(g => new { g.Key, Count = g.LongCount() })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return new SecretEncryptionSummary(false, groups.FirstOrDefault(x => x.Key is null)?.Count ?? 0,
                groups.Where(x => x.Key is not null).ToDictionary(x => x.Key, x => x.Count, StringComparer.Ordinal));
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var batch = await repository.ReadBatchAsync(null, 100, token);</code></example>
    public Task<Result<StoredSecretPage>> ReadBatchAsync(string continuationToken, int size, CancellationToken cancellationToken) =>
        this.InScopeAsync<StoredSecretPage>(async db =>
        {
            // Re-encryption changes the key id. Seek on immutable identity to avoid revisiting migrated rows.
            var binding = $"{db.Database.ProviderName}:migration";
            var query = Versions(db);
            if (continuationToken is not null)
            {
                if (!TryCursor(continuationToken, binding, out var after) || after?.Split('/') is not [var id, var number] ||
                    !long.TryParse(id, out var secretId) || !long.TryParse(number, out var version))
                {
                    return SecretFailure.Of<StoredSecretPage>("SecretInvalidCursor");
                }

                query = query.Where(x => x.Version.SecretId >= secretId &&
                    (x.Version.SecretId > secretId || x.Version.VersionNumber > version));
            }

            var take = Math.Clamp(size, 1, 1000);
            var rows = await query.OrderBy(x => x.Version.SecretId).ThenBy(x => x.Version.VersionNumber)
                .Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);
            var next = rows.Count == take ? Encode(binding, $"{rows[^1].Version.SecretId}/{rows[^1].Version.VersionNumber}") : null;
            return new StoredSecretPage(rows.Select(ToStored).ToArray(), next);
        }, cancellationToken);

    // Only the startup path receives this private instance. Normal operations always see the seed barrier.
    internal EntityFrameworkSecretsProvider<TDbContext> ForInitialization() => new(scopes, gate, requiresKeyTable) { Initializing = true };

    internal static string MapPath(string name) => name.Replace("--", ":", StringComparison.Ordinal);

    private async Task<Result<T>> InScopeAsync<T>(Func<TDbContext, Task<Result<T>>> operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.CanAccess)
        {
            return SecretFailure.Of<T>("SecretsNotReady");
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (!this.CanAccess)
            {
                return SecretFailure.Of<T>("SecretsNotReady");
            }

            var db = scope.ServiceProvider.GetRequiredService<TDbContext>();
            return this.CanAccess ? await gate.ExecuteAsync(db, operation).ConfigureAwait(false) : SecretFailure.Of<T>("SecretsNotReady");
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return SecretFailure.Of<T>("SecretUnavailable");
        }
    }

    private static IQueryable<SecretNameEntity> FilterNames(TDbContext db, string prefix, string after)
    {
        var query = db.SecretNames.AsNoTracking();
        if (!string.IsNullOrEmpty(prefix))
        {
            query = query.Where(x => x.NormalizedName.StartsWith(prefix));
            // SQLite's default LIKE is case insensitive, so it cannot use a binary index without a range.
            if (db.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite" && prefix[^1] < '\ud7ff')
            {
                var end = prefix[..^1] + (char)(prefix[^1] + 1);
                // A second lower bound can make SQLite walk the preceding prefix on every page.
                query = query.Where(x => string.Compare(x.NormalizedName, end) < 0);
                if (after is null)
                {
                    query = query.Where(x => string.Compare(x.NormalizedName, prefix) >= 0);
                }
            }
        }

        return after is null ? query : query.Where(x => string.Compare(x.NormalizedName, after) > 0);
    }

    private static IQueryable<VersionRow> Versions(TDbContext db) =>
        from name in db.SecretNames.AsNoTracking()
        join version in db.SecretVersions.AsNoTracking() on name.SecretId equals version.SecretId
        select new VersionRow { Name = name, Version = version };

    private static SecretInfo Metadata(SecretNameEntity row) =>
        new(row.Name, row.CurrentVersion.ToString(CultureInfo.InvariantCulture), row.Revision, row.IsSecret,
            row.IsBinary, row.ContentType, row.Description, row.Enabled, row.ExpiresAtUtc, row.CreatedAtUtc,
            row.UpdatedAtUtc, row.DeletedAtUtc, row.RecoverUntilUtc);

    private static StoredSecret ToStored(VersionRow row)
    {
        var name = row.Name;
        var version = row.Version;
        var current = version.VersionNumber == name.CurrentVersion;
        if (current && (name.IsSecret != version.IsSecret || name.IsBinary != version.IsBinary || name.ContentType != version.ContentType))
        {
            throw new InvalidDataException("Inconsistent current secret metadata.");
        }

        var info = new SecretInfo(name.Name, version.VersionNumber.ToString(CultureInfo.InvariantCulture), name.Revision,
            version.IsSecret, version.IsBinary, version.ContentType, version.Description, name.Enabled, version.ExpiresAtUtc,
            version.CreatedAtUtc, current ? name.UpdatedAtUtc : version.UpdatedAtUtc, name.DeletedAtUtc, name.RecoverUntilUtc, current);
        return new StoredSecret(info, version.Payload, version.Encrypted, version.EncryptionKeyId);
    }

    private static string Encode(string binding, string position) =>
        Base64UrlHelper.Encode(JsonSerializer.SerializeToUtf8Bytes(new Cursor(typeof(TDbContext).FullName, binding, position)));

    private static bool TryCursor(string token, string binding, out string position)
    {
        position = null;
        if (token is null)
        {
            return true;
        }

        if (token.Length > 8192)
        {
            return false;
        }

        try
        {
            var cursor = JsonSerializer.Deserialize<Cursor>(Base64UrlHelper.Decode(token));
            if (cursor?.Provider != typeof(TDbContext).FullName || cursor.Binding != binding || string.IsNullOrEmpty(cursor.Position))
            {
                return false;
            }

            position = cursor.Position;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return false;
        }
    }

    private sealed record Cursor(string Provider, string Binding, string Position);

    private sealed class VersionRow
    {
        /// <summary>Gets the name's current status and revision.</summary>
        /// <example><code>var revision = row.Name.Revision;</code></example>
        public SecretNameEntity Name { get; init; }

        /// <summary>Gets the selected retained version.</summary>
        /// <example><code>var number = row.Version.VersionNumber;</code></example>
        public SecretVersionEntity Version { get; init; }
    }
}
