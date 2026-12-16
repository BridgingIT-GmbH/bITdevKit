namespace BridgingIT.DevKit.Common;

/// <summary>Inspects and manages the selected store. Management returns metadata only.</summary>
/// <example><code>var result = await service.SetAsync("shipping", value, token);</code></example>
public interface ISecretService
{
    /// <summary>Gets backend capabilities independently of the write switch.</summary>
    /// <example><code>var recovery = service.Capabilities.Recovery;</code></example>
    SecretCapabilities Capabilities { get; }

    /// <summary>Indicates whether the host permits store changes.</summary>
    /// <example><code>var enabled = service.AllowSecretOperations;</code></example>
    bool AllowSecretOperations { get; }

    /// <summary>Lists current keys, optionally narrowed by prefix.</summary>
    /// <example><code>var page = await service.ListAsync(new("shipping-"));</code></example>
    Task<Result<SecretPage>> ListAsync(SecretQuery query = null, CancellationToken cancellationToken = default);

    /// <summary>Lists deleted names and recovery deadlines.</summary>
    /// <example><code>var deleted = await service.ListDeletedAsync();</code></example>
    Task<Result<SecretPage>> ListDeletedAsync(SecretQuery query = null, CancellationToken cancellationToken = default);

    /// <summary>Lists retained versions of one key.</summary>
    /// <example><code>var history = await service.ListVersionsAsync("shipping");</code></example>
    Task<Result<SecretPage>> ListVersionsAsync(string name, SecretQuery query = null, CancellationToken cancellationToken = default);

    /// <summary>Reads current metadata, including the revision for a conditional write.</summary>
    /// <example><code>var info = await service.GetInfoAsync("shipping");</code></example>
    Task<Result<SecretInfo>> GetInfoAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Returns counts for encryption key rotation.</summary>
    /// <example><code>var counts = await service.GetEncryptionSummaryAsync();</code></example>
    Task<Result<SecretEncryptionSummary>> GetEncryptionSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>Bypasses the retained value and returns updated metadata.</summary>
    /// <example><code>var info = await service.RefreshAsync("shipping");</code></example>
    Task<Result<SecretInfo>> RefreshAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Removes a local cache entry without fetching data.</summary>
    /// <example><code>await service.InvalidateAsync("shipping");</code></example>
    Task<Result> InvalidateAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Clears the local value cache and counts evicted entries.</summary>
    /// <example><code>var count = await service.InvalidateAllAsync();</code></example>
    Task<Result<int>> InvalidateAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Stores secret text using the revision observed when the operation starts.</summary>
    /// <example><code>await service.SetAsync("shipping", value, token);</code></example>
    Task<Result<SecretInfo>> SetAsync(string name, string value, CancellationToken cancellationToken);

    /// <summary>Creates a new text version. Changing classification requires resubmission.</summary>
    /// <example><code>await service.SetAsync("partner-id", id, isSecret: false);</code></example>
    Task<Result<SecretInfo>> SetAsync(string name, string value, bool isSecret = true, string contentType = null, string description = null,
        DateTimeOffset? expiresAt = null, string expectedRevision = null, CancellationToken cancellationToken = default);

    /// <summary>Stores a copy of the binary payload without converting it to text.</summary>
    /// <example><code>await service.SetAsync("shipping-pfx", bytes, contentType: "application/x-pkcs12");</code></example>
    Task<Result<SecretInfo>> SetAsync(string name, ReadOnlyMemory<byte> value, string contentType = "application/octet-stream", bool isSecret = true,
        string description = null, DateTimeOffset? expiresAt = null, string expectedRevision = null, CancellationToken cancellationToken = default);

    /// <summary>Copies an earlier value and classification into a new current version.</summary>
    /// <example><code>await service.RestoreVersionAsync("shipping", "3");</code></example>
    Task<Result<SecretInfo>> RestoreVersionAsync(string name, string version, string expectedRevision = null, CancellationToken cancellationToken = default);

    /// <summary>Blocks consumption without removing the key.</summary>
    /// <example><code>await service.DisableAsync("shipping");</code></example>
    Task<Result<SecretInfo>> DisableAsync(string name, string expectedRevision = null, CancellationToken cancellationToken = default);

    /// <summary>Enables the current version without extending its expiry.</summary>
    /// <example><code>await service.EnableAsync("shipping");</code></example>
    Task<Result<SecretInfo>> EnableAsync(string name, string expectedRevision = null, CancellationToken cancellationToken = default);

    /// <summary>Soft-deletes a key and reserves its name.</summary>
    /// <example><code>await service.DeleteAsync("shipping");</code></example>
    Task<Result<SecretInfo>> DeleteAsync(string name, string expectedRevision = null, CancellationToken cancellationToken = default);

    /// <summary>Revives an eligible deleted name without creating another version.</summary>
    /// <example><code>await service.RecoverAsync("shipping");</code></example>
    Task<Result<SecretInfo>> RecoverAsync(string name, string expectedRevision = null, CancellationToken cancellationToken = default);

    /// <summary>Protects retained versions with the active key without changing their logical versions.</summary>
    /// <example><code>var report = await service.ReEncryptAllAsync();</code></example>
    Task<Result<SecretMigrationReport>> ReEncryptAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Rewraps one master key with the current certificate, preserving all encrypted values.</summary>
    /// <example><code>var result = await service.RewrapEncryptionKeyAsync(token);</code></example>
    Task<Result> RewrapEncryptionKeyAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(SecretFailure.Of("SecretUnsupported"));

    /// <summary>Migrates managed versions to certificate protection using the previous keys for this call only.</summary>
    /// <example><code>var report = await service.MigrateToCertificateAsync(previousKeys, token);</code></example>
    Task<Result<SecretMigrationReport>> MigrateToCertificateAsync(IEncryptionKeyProvider previousKeys, CancellationToken cancellationToken = default) =>
        Task.FromResult(SecretFailure.Of<SecretMigrationReport>("SecretUnsupported"));
}
