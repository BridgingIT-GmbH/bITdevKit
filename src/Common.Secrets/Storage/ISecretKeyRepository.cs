namespace BridgingIT.DevKit.Common;

/// <summary>Optional storage for one revision-checked, certificate-protected master key.</summary>
/// <example><code>var key = await repository.ReadKeyAsync(token);</code></example>
public interface ISecretKeyRepository
{
    /// <summary>Reads the key, returning SecretMissing only when the slot is empty.</summary>
    /// <example><code>var key = await repository.ReadKeyAsync(token);</code></example>
    Task<Result<SecretKeyEnvelope>> ReadKeyAsync(CancellationToken cancellationToken);

    /// <summary>Creates the first key. Only an explicit migration may initialize a store with retained versions.</summary>
    /// <example><code>var created = await repository.TryCreateKeyAsync(envelope, false, token);</code></example>
    Task<Result> TryCreateKeyAsync(SecretKeyEnvelope envelope, bool migration, CancellationToken cancellationToken);

    /// <summary>Changes the wrapping certificate when the key ID and expected revision still match.</summary>
    /// <example><code>var changed = await repository.TryReplaceKeyAsync(replacement, revision, token);</code></example>
    Task<Result> TryReplaceKeyAsync(SecretKeyEnvelope envelope, string expectedRevision, CancellationToken cancellationToken);
}
