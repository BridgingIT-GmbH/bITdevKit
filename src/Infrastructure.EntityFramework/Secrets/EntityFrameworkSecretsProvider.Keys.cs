namespace BridgingIT.DevKit.Common;

using Microsoft.Data.SqlClient;

/// <summary>Protects the single Secrets key slot with the same readiness gate and transaction policy as stored versions.</summary>
/// <example><code>var current = await repository.ReadKeyAsync(token);</code></example>
public sealed partial class EntityFrameworkSecretsProvider<TDbContext>
{
    /// <inheritdoc />
    /// <example><code>var current = await repository.ReadKeyAsync(token);</code></example>
    public Task<Result<SecretKeyEnvelope>> ReadKeyAsync(CancellationToken cancellationToken) =>
        this.InScopeAsync<SecretKeyEnvelope>(async db =>
        {
            try
            {
                var row = await db.SecretEncryptionKeys.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == 1, cancellationToken).ConfigureAwait(false);
                return row == null ? SecretFailure.Of<SecretKeyEnvelope>("SecretMissing")
                    : new SecretKeyEnvelope(row.Format, row.KeyId, row.Fingerprint, row.WrappedKey, row.Revision);
            }
            catch (Exception exception) when (KeyError(exception) != null)
            {
                return SecretFailure.Of<SecretKeyEnvelope>(KeyError(exception));
            }
        }, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var result = await repository.TryCreateKeyAsync(candidate, false, token);</code></example>
    public async Task<Result> TryCreateKeyAsync(SecretKeyEnvelope envelope, bool migration, CancellationToken cancellationToken) =>
        await this.InScopeAsync<bool>(async db =>
        {
            try
            {
                return await this.InTransactionAsync<bool>(db, async () =>
                {
                    if (!migration && await db.SecretVersions.AnyAsync(cancellationToken).ConfigureAwait(false))
                    {
                        // A concurrent first writer may already have committed both the wrapper and a version.
                        return await db.SecretEncryptionKeys.AnyAsync(cancellationToken).ConfigureAwait(false)
                            ? SecretFailure.Of<bool>("SecretConflict") : SecretFailure.Of<bool>("SecretEncryption");
                    }

                    db.SecretEncryptionKeys.Add(new()
                    {
                        Format = envelope.Format,
                        KeyId = envelope.KeyId,
                        Fingerprint = envelope.Fingerprint,
                        WrappedKey = envelope.WrappedKey,
                        Revision = envelope.Revision
                    });
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (KeyError(exception) != null)
            {
                return SecretFailure.Of<bool>(KeyError(exception));
            }
            catch (DbUpdateException) when (this.CanAccess)
            {
                if (await db.SecretEncryptionKeys.AsNoTracking().AnyAsync(cancellationToken).ConfigureAwait(false))
                {
                    return SecretFailure.Of<bool>("SecretConflict");
                }

                throw;
            }
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <example><code>var result = await repository.TryReplaceKeyAsync(next, expected, token);</code></example>
    public async Task<Result> TryReplaceKeyAsync(SecretKeyEnvelope envelope, string expectedRevision, CancellationToken cancellationToken) =>
        await this.InScopeAsync<bool>(async db =>
        {
            try
            {
                var count = await db.SecretEncryptionKeys
                    .Where(x => x.Id == 1 && x.KeyId == envelope.KeyId && x.Revision == expectedRevision)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.Format, envelope.Format)
                        .SetProperty(x => x.Fingerprint, envelope.Fingerprint)
                        .SetProperty(x => x.WrappedKey, envelope.WrappedKey)
                        .SetProperty(x => x.Revision, envelope.Revision), cancellationToken).ConfigureAwait(false);
                return count == 1 ? true : SecretFailure.Of<bool>("SecretConflict");
            }
            catch (Exception exception) when (KeyError(exception) != null)
            {
                return SecretFailure.Of<bool>(KeyError(exception));
            }
        }, cancellationToken).ConfigureAwait(false);

    private static string KeyError(Exception exception) => exception.GetBaseException() switch
    {
        SqlException { Number: 229 or 230 } => "SecretDenied",
        SqlException { Number: 207 or 208 } => "ConfigurationError",
        SqlException { Number: 2601 or 2627 } => "SecretConflict",
        _ => null
    };
}
