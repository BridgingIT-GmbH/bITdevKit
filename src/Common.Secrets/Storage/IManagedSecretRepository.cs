namespace BridgingIT.DevKit.Common;

/// <summary>One stored version. Payload is plaintext or the complete keyed envelope.</summary>
/// <example><code>var stored = new StoredSecret(info, bytes, true, "current");</code></example>
public sealed class StoredSecret(SecretInfo info, ReadOnlyMemory<byte> payload, bool encrypted, string keyId)
{
    private readonly byte[] data = payload.ToArray();

    /// <summary>Gets the logical metadata for this version.</summary>
    /// <example><code>var version = stored.Info.Version;</code></example>
    public SecretInfo Info { get; } = info;

    /// <summary>Indicates whether the stored bytes use the DevKit keyed envelope.</summary>
    /// <example><code>var encrypted = stored.Encrypted;</code></example>
    public bool Encrypted { get; } = encrypted;

    /// <summary>Gets the identifier of the protecting key for indexed counts.</summary>
    /// <example><code>var id = stored.KeyId;</code></example>
    public string KeyId { get; } = keyId;

    /// <summary>Returns a copy of the exact storage representation.</summary>
    /// <example><code>var bytes = stored.GetPayload();</code></example>
    public byte[] GetPayload() => this.data.ToArray();
}

/// <summary>One bounded page of versions for maintenance, ordered by immutable identity.</summary>
/// <example><code>var page = new StoredSecretPage(items, next);</code></example>
public sealed record StoredSecretPage(IReadOnlyList<StoredSecret> Items, string ContinuationToken = null);

/// <summary>Describes the result of a single retention batch.</summary>
/// <example><code>var result = new SecretSweep(2, 10, 0);</code></example>
public sealed record SecretSweep(int RemovedNames, int RemovedVersions, int Skipped, int Failed = 0);

/// <summary>Persistence primitives for managed stores. Compare revisions and mutate in one transaction.</summary>
/// <example><code>var meta = await repository.GetInfoAsync(normalizedName, token);</code></example>
public interface IManagedSecretRepository
{
    /// <summary>Validates readiness before any I/O. Initialization uses a separate, restricted path.</summary>
    /// <example><code>var ready = repository.CheckReady();</code></example>
    Result CheckReady() => Result.Success();

    /// <summary>Probes metadata schema access, without reading any row.</summary>
    /// <example><code>var result = await repository.CheckHealthAsync(token);</code></example>
    Task<Result> CheckHealthAsync(CancellationToken cancellationToken);

    /// <summary>Gets current metadata including deleted keys. Return SecretMissing for absent keys.</summary>
    /// <example><code>var meta = await repository.GetInfoAsync("SHIPPING", token);</code></example>
    Task<Result<SecretInfo>> GetInfoAsync(string normalizedName, CancellationToken cancellationToken);

    /// <summary>Loads one retained version by number, or current when version is null. Include current name state.</summary>
    /// <example><code>var current = await repository.ReadAsync("SHIPPING", null, token);</code></example>
    Task<Result<StoredSecret>> ReadAsync(string normalizedName, string version, CancellationToken cancellationToken);

    /// <summary>Lists current metadata, using exclusive normalized name cursors scoped to the filter.</summary>
    /// <example><code>var page = await repository.ListAsync(new(), token);</code></example>
    Task<Result<SecretPage>> ListAsync(SecretQuery query, CancellationToken cancellationToken);

    /// <summary>Lists retained metadata for a single name.</summary>
    /// <example><code>var page = await repository.ListVersionsAsync("SHIPPING", new(), token);</code></example>
    Task<Result<SecretPage>> ListVersionsAsync(string normalizedName, SecretQuery query, CancellationToken cancellationToken);

    /// <summary>Commits the next metadata and optional new version, pruning excess history atomically.
    /// A null expected revision means insert only. Return SecretConflict for any stale revision.</summary>
    /// <example><code>var result = await repository.CommitAsync(info, null, initial, 5, token);</code></example>
    Task<Result> CommitAsync(SecretInfo info, string expectedRevision, StoredSecret newVersion, int versionLimit, CancellationToken cancellationToken);

    /// <summary>Counts all stored versions by encryption key using metadata only.</summary>
    /// <example><code>var counts = await repository.GetEncryptionSummaryAsync(token);</code></example>
    Task<Result<SecretEncryptionSummary>> GetEncryptionSummaryAsync(CancellationToken cancellationToken);

    /// <summary>Pages all versions, including deleted keys, returning current revision for each.</summary>
    /// <example><code>var batch = await repository.ReadBatchAsync(null, 100, token);</code></example>
    Task<Result<StoredSecretPage>> ReadBatchAsync(string continuationToken, int size, CancellationToken cancellationToken);

    /// <summary>Replaces only storage fields, comparing name revision and original encryption metadata atomically.</summary>
    /// <example><code>var result = await repository.ReplacePayloadAsync(previous, replacement, token);</code></example>
    Task<Result> ReplacePayloadAsync(StoredSecret previous, StoredSecret replacement, CancellationToken cancellationToken);

    /// <summary>Removes at most the batch size of deleted keys. Recheck revision and deadline in the transaction.</summary>
    /// <example><code>var result = await repository.SweepAsync(clock.GetUtcNow(), 100, token);</code></example>
    Task<Result<SecretSweep>> SweepAsync(DateTimeOffset now, int size, CancellationToken cancellationToken);
}
