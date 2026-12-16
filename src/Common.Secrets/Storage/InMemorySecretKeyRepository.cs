namespace BridgingIT.DevKit.Common;

/// <summary>Holds the certificate-wrapped key for a single in-memory store.</summary>
/// <example><code>var result = await repository.ReadKeyAsync(token);</code></example>
public sealed class InMemorySecretKeyRepository : ISecretKeyRepository
{
    private SecretKeyEnvelope current;

    /// <inheritdoc />
    /// <example><code>var result = await repository.ReadKeyAsync(token);</code></example>
    public Task<Result<SecretKeyEnvelope>> ReadKeyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = Volatile.Read(ref this.current);
        return Task.FromResult(value == null
            ? SecretFailure.Of<SecretKeyEnvelope>("SecretMissing")
            : Result<SecretKeyEnvelope>.Success(Copy(value)));
    }

    /// <inheritdoc />
    /// <example><code>var created = await repository.TryCreateKeyAsync(envelope, false, token);</code></example>
    public Task<Result> TryCreateKeyAsync(SecretKeyEnvelope envelope, bool migration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Interlocked.CompareExchange(ref this.current, Copy(envelope), null) == null
            ? Result.Success() : SecretFailure.Of("SecretConflict"));
    }

    /// <inheritdoc />
    /// <example><code>var changed = await repository.TryReplaceKeyAsync(envelope, revision, token);</code></example>
    public Task<Result> TryReplaceKeyAsync(SecretKeyEnvelope envelope, string expectedRevision, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previous = Volatile.Read(ref this.current);
        return Task.FromResult(previous != null && previous.Revision == expectedRevision && previous.KeyId == envelope.KeyId
            && ReferenceEquals(Interlocked.CompareExchange(ref this.current, Copy(envelope), previous), previous)
            ? Result.Success() : SecretFailure.Of("SecretConflict"));
    }

    private static SecretKeyEnvelope Copy(SecretKeyEnvelope value) => value with { WrappedKey = value.WrappedKey.ToArray() };
}
