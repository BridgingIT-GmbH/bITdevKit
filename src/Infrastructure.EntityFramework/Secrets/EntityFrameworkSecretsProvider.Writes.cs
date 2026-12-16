// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Globalization;

/// <summary>Persists logical edits, storage-only changes and retention using database concurrency checks.</summary>
/// <example><code>await repository.CommitAsync(info, revision, version, 5, token);</code></example>
public sealed partial class EntityFrameworkSecretsProvider<TDbContext>
{
    /// <inheritdoc />
    /// <example><code>var result = await repository.CommitAsync(info, revision, version, 5, token);</code></example>
    public async Task<Result> CommitAsync(SecretInfo info, string expectedRevision, StoredSecret newVersion,
        int versionLimit, CancellationToken cancellationToken) =>
        await this.InScopeAsync<bool>(async db =>
        {
            var normalizedName = SecretNames.Normalize(info.Name);
            try
            {
                return await this.InTransactionAsync<bool>(db, async () =>
                {
                    var names = db.SecretNames;
                    SecretNameEntity name;
                    if (expectedRevision is null)
                    {
                        name = new SecretNameEntity
                        {
                            Name = info.Name,
                            NormalizedName = normalizedName,
                            ConfigurationPath = MapPath(normalizedName)
                        };
                        names.Add(name);
                    }
                    else
                    {
                        name = await names.AsTracking().SingleOrDefaultAsync(x => x.NormalizedName == normalizedName, cancellationToken)
                            .ConfigureAwait(false);
                        if (name?.Revision != expectedRevision)
                        {
                            return SecretFailure.Of<bool>("SecretConflict");
                        }
                    }

                    name.CurrentVersion = long.Parse(info.Version, CultureInfo.InvariantCulture);
                    name.Enabled = info.Enabled;
                    name.Revision = info.Revision;
                    name.IsBinary = info.IsBinary;
                    name.IsSecret = info.IsSecret;
                    name.ContentType = info.ContentType;
                    name.Description = info.Description;
                    name.CreatedAtUtc = info.CreatedAt;
                    name.UpdatedAtUtc = info.UpdatedAt;
                    name.ExpiresAtUtc = info.ExpiresAt;
                    name.DeletedAtUtc = info.DeletedAt;
                    name.RecoverUntilUtc = info.RecoverUntil;

                    // Acquire the revision before adding a version. The transaction also covers pruning.
                    if (!this.CanAccess)
                    {
                        return SecretFailure.Of<bool>("SecretsNotReady");
                    }

                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    if (newVersion is not null)
                    {
                        if (!this.CanAccess)
                        {
                            return SecretFailure.Of<bool>("SecretsNotReady");
                        }

                        var versions = db.SecretVersions;
                        versions.Add(new SecretVersionEntity
                        {
                            SecretId = name.SecretId,
                            VersionNumber = name.CurrentVersion,
                            IsSecret = info.IsSecret,
                            IsBinary = info.IsBinary,
                            ContentType = info.ContentType,
                            Description = info.Description,
                            ExpiresAtUtc = info.ExpiresAt,
                            CreatedAtUtc = newVersion.Info.CreatedAt,
                            UpdatedAtUtc = newVersion.Info.UpdatedAt,
                            Encrypted = newVersion.Encrypted,
                            EncryptionKeyId = newVersion.KeyId,
                            Payload = newVersion.GetPayload()
                        });
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                        var through = name.CurrentVersion - Math.Max(versionLimit, 1);
                        if (through > 0)
                        {
                            if (!this.CanAccess)
                            {
                                return SecretFailure.Of<bool>("SecretsNotReady");
                            }

                            await versions.Where(x => x.SecretId == name.SecretId && x.VersionNumber <= through)
                                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }

                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                return SecretFailure.Of<bool>("SecretConflict");
            }
            catch (DbUpdateException) when (expectedRevision is null && this.CanAccess)
            {
                // Both seeders may observe a missing name. Only a competing committed insert is a conflict.
                if (await db.SecretNames.AsNoTracking()
                    .AnyAsync(x => x.NormalizedName == normalizedName, cancellationToken).ConfigureAwait(false))
                {
                    return SecretFailure.Of<bool>("SecretConflict");
                }

                throw;
            }
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <example><code>await repository.ReplacePayloadAsync(previous, replacement, token);</code></example>
    public async Task<Result> ReplacePayloadAsync(StoredSecret previous, StoredSecret replacement, CancellationToken cancellationToken) =>
        await this.InScopeAsync<bool>(async db =>
        {
            var normalized = SecretNames.Normalize(previous.Info.Name);
            var number = long.Parse(previous.Info.Version, CultureInfo.InvariantCulture);
            var payload = replacement.GetPayload();
            var owners = db.SecretNames
                .Where(x => x.NormalizedName == normalized && x.Revision == previous.Info.Revision)
                .Select(x => x.SecretId);

            var changed = await db.SecretVersions
                .Where(x => owners.Contains(x.SecretId) && x.VersionNumber == number &&
                    x.Encrypted == previous.Encrypted && x.EncryptionKeyId == previous.KeyId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Encrypted, replacement.Encrypted)
                    .SetProperty(x => x.EncryptionKeyId, replacement.KeyId)
                    .SetProperty(x => x.Payload, payload), cancellationToken).ConfigureAwait(false);
            return changed == 1 ? Result<bool>.Success(true) : SecretFailure.Of<bool>("SecretConflict");
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <example><code>var sweep = await repository.SweepAsync(clock.GetUtcNow(), 100, token);</code></example>
    public Task<Result<SecretSweep>> SweepAsync(DateTimeOffset now, int size, CancellationToken cancellationToken) =>
        this.InScopeAsync<SecretSweep>(async db =>
        {
            var candidates = await db.SecretNames.AsNoTracking()
                .Where(x => x.RecoverUntilUtc <= now && x.DeletedAtUtc != null)
                .OrderBy(x => x.RecoverUntilUtc).ThenBy(x => x.SecretId)
                .Take(Math.Clamp(size, 1, 1000))
                .Select(x => new { x.SecretId, x.Revision, Versions = db.SecretVersions.Count(v => v.SecretId == x.SecretId) })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                return new SecretSweep(0, 0, 0);
            }

            return await this.InTransactionAsync<SecretSweep>(db, async () =>
            {
                var removed = 0;
                var versions = 0;
                foreach (var item in candidates)
                {
                    if (!this.CanAccess)
                    {
                        return SecretFailure.Of<SecretSweep>("SecretsNotReady");
                    }

                    // A concurrent recovery or replacement invalidates only this candidate. The FK cascades atomically.
                    var count = await db.SecretNames
                        .Where(x => x.SecretId == item.SecretId && x.Revision == item.Revision &&
                            x.DeletedAtUtc != null && x.RecoverUntilUtc <= now)
                        .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                    removed += count;
                    versions += count * item.Versions;
                }

                return new SecretSweep(removed, versions, candidates.Count - removed);
            }, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private Task<Result<T>> InTransactionAsync<T>(TDbContext db, Func<Task<Result<T>>> operation, CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            if (!this.CanAccess)
            {
                return SecretFailure.Of<T>("SecretsNotReady");
            }

            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
            if (!this.CanAccess)
            {
                return SecretFailure.Of<T>("SecretsNotReady");
            }

            var result = await operation().ConfigureAwait(false);
            if (result.IsSuccess)
            {
                if (!this.CanAccess)
                {
                    return SecretFailure.Of<T>("SecretsNotReady");
                }

                await transaction.CommitAsync(token).ConfigureAwait(false);
            }

            return result;
        }, cancellationToken);
}
