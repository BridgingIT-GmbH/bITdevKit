namespace BridgingIT.DevKit.Common;

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using PinnedKey = SecretEncryption.PinnedKey;

/// <summary>Resolves the managed store's wrapped key for one operation at a time.</summary>
/// <example><code>ef.WithEncryptionCertificate("current", "previous");</code></example>
public sealed class CertificateEncryptionKeyProvider
{
    private readonly IServiceProvider services;
    private readonly string storeId;
    private readonly ManagedSecretsOptions options;
    private readonly ISecretKeyRepository repository;
    private readonly SecretTelemetry telemetry;
    private readonly TimeProvider clock;
    private readonly Dictionary<Binding, SharedKey> active = [];
    internal volatile string status = "Not checked";

    internal CertificateEncryptionKeyProvider(IServiceProvider services, string storeId, ManagedSecretsOptions options, ISecretKeyRepository repository)
    {
        this.services = services;
        this.storeId = storeId;
        this.options = options;
        this.repository = repository;
        this.telemetry = services.GetRequiredService<SecretTelemetry>();
        this.clock = services.GetRequiredService<TimeProvider>();
    }

    internal CertificateEncryptionKeyProvider ForRepository(ISecretKeyRepository other) =>
        new(this.services, this.storeId, this.options, other);

    internal async Task<Result<PinnedKey>> ResolveAsync(string keyId, bool migration, CancellationToken token)
    {
        var read = await this.repository.ReadKeyAsync(token);
        if (read.IsFailure && keyId == null && SecretFailure.Code(read) == "SecretMissing")
        {
            read = await this.ProvisionAsync(migration, token);
        }

        if (read.IsFailure)
        {
            return Failure<PinnedKey>(read);
        }

        if (keyId != null && read.Value.KeyId != keyId)
        {
            return SecretFailure.Of<PinnedKey>("SecretEncryption");
        }

        // A continuing migration is a write even when it requires the key ID from an earlier page.
        return await this.UnlockAsync(read.Value, keyId == null || migration, token);
    }

    internal async Task<Result> RewrapAsync(CancellationToken token)
    {
        using var entry = LookupChain.Enter("SecretEncryption", this.storeId);
        if (entry == null)
        {
            return SecretFailure.Of("CircularDependency");
        }

        try
        {
            var read = await this.repository.ReadKeyAsync(token);
            if (read.IsFailure)
            {
                return Failure<bool>(read).Unwrap();
            }

            var original = read.Value;
            var unlocked = await this.UnlockAsync(original, false, token);
            if (unlocked.IsFailure)
            {
                return unlocked.Unwrap();
            }

            using var key = unlocked.Value;
            var current = await this.GetLeaseAsync(this.options.CertificateName, true, token);
            if (current.IsFailure)
            {
                return Failure<bool>(current).Unwrap();
            }

            using var lease = current.Value;
            var fingerprint = CertificateKeyWrapper.Fingerprint(lease.Certificate);
            var material = await key.GetActiveKeyAsync(token);
            if (original.Fingerprint == fingerprint)
            {
                return VerifyWinner(lease, original, material, this.storeId);
            }

            var replacement = CertificateKeyWrapper.Wrap(lease.Certificate, this.storeId, original.KeyId, material.Key.Span);
            var result = await this.repository.TryReplaceKeyAsync(replacement, original.Revision, token);
            if (SecretFailure.Code(result) != "SecretConflict")
            {
                return result;
            }

            var winner = await this.repository.ReadKeyAsync(token);
            return winner.IsSuccess && winner.Value.KeyId == original.KeyId && winner.Value.Fingerprint == fingerprint
                ? VerifyWinner(lease, winner.Value, material, this.storeId)
                : SecretFailure.Of("SecretConflict");
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return SecretFailure.Of("SecretEncryption");
        }
    }

    private static Result VerifyWinner(CertificateLease lease, SecretKeyEnvelope envelope, EncryptionKeyMaterial expected, string storeId)
    {
        var bytes = CertificateKeyWrapper.Unwrap(lease.Certificate, storeId, envelope);
        try
        {
            return CryptographicOperations.FixedTimeEquals(bytes, expected.Key.Span) ? Result.Success() : SecretFailure.Of("SecretConflict");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<Result<SecretKeyEnvelope>> ProvisionAsync(bool migration, CancellationToken token)
    {
        var started = this.clock.GetTimestamp();
        var current = await this.GetLeaseAsync(this.options.CertificateName, true, token);
        if (current.IsFailure)
        {
            return Failure<SecretKeyEnvelope>(current);
        }

        using var lease = current.Value;
        var key = RandomNumberGenerator.GetBytes(EncryptionHelper.Aes256KeySizeBytes);
        var outcome = SecretFailure.Of("SecretEncryption");
        try
        {
            var id = SecretKeyEnvelope.Prefix + Guid.NewGuid().ToString("N");
            var envelope = CertificateKeyWrapper.Wrap(lease.Certificate, this.storeId, id, key);
            outcome = await this.repository.TryCreateKeyAsync(envelope, migration, token);
            if (outcome.IsSuccess)
            {
                return Result<SecretKeyEnvelope>.Success(envelope);
            }

            // The winner's committed key is the only one that may protect data.
            return SecretFailure.Code(outcome) == "SecretConflict"
                ? await this.repository.ReadKeyAsync(token)
                : Result<SecretKeyEnvelope>.Failure(outcome);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            this.telemetry.Audit("wrap", "*", null, outcome, started);
        }
    }

    private async Task<Result<PinnedKey>> UnlockAsync(SecretKeyEnvelope envelope, bool writing, CancellationToken token)
    {
        foreach (var name in this.options.History.Prepend(this.options.CertificateName))
        {
            var current = name == this.options.CertificateName;
            var acquired = await this.GetLeaseAsync(name, current && writing, token);
            if (acquired.IsFailure)
            {
                if (writing || SecretFailure.Code(acquired) == "CircularDependency")
                {
                    return Failure<PinnedKey>(acquired);
                }

                continue;
            }

            using var lease = acquired.Value;
            if (CertificateKeyWrapper.Fingerprint(lease.Certificate) != envelope.Fingerprint)
            {
                this.status = "Rewrap required";
                if (writing)
                {
                    break;
                }

                continue;
            }

            var result = await this.PinAsync(envelope, lease, token);
            this.status = result.IsFailure ? "Unlock failed" : current ? "Current" : "Rewrap required";
            return result;
        }

        return SecretFailure.Of<PinnedKey>("SecretEncryption");
    }

    private async Task<Result<CertificateLease>> GetLeaseAsync(string name, bool writing, CancellationToken token)
    {
        if (writing && this.services.GetService<ICertificateProvider>() is { } provider)
        {
            return await provider.GetAsync(name, token);
        }

        if (!writing && this.services.GetService<ICertificateBindingProvider>() is { } bindings)
        {
            return await bindings.GetForDecryptionAsync(name, token);
        }

        return SecretFailure.Of<CertificateLease>("SecretEncryption");
    }

    private async Task<Result<PinnedKey>> PinAsync(SecretKeyEnvelope envelope, CertificateLease lease, CancellationToken token)
    {
        // Share only overlapping operations. A changed row, binding or certificate generation cannot join a previous unwrap.
        var binding = new Binding(envelope.Format, envelope.KeyId, envelope.Revision, envelope.Fingerprint,
            Convert.ToHexString(SHA256.HashData(envelope.WrappedKey)), lease.Name, lease.Generation);
        SharedKey shared;
        bool owner;
        lock (this.active)
        {
            owner = !this.active.TryGetValue(binding, out shared);
            if (owner)
            {
                this.active.Add(binding, shared = new());
            }

            shared.Users++;
        }

        var pinned = false;
        try
        {
            if (owner)
            {
                var started = this.clock.GetTimestamp();
                EncryptionKeyMaterial material = null;
                try
                {
                    var bytes = CertificateKeyWrapper.Unwrap(lease.Certificate, this.storeId, envelope);
                    try
                    {
                        material = new EncryptionKeyMaterial(envelope.KeyId, bytes);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(bytes);
                    }
                }
                catch (CryptographicException)
                {
                    // Report the same sanitized failure to the owner and all overlapping callers.
                }
                finally
                {
                    shared.Material = material;
                    shared.Ready.SetResult(material);
                    this.telemetry.RecordOperation("unwrap", material == null ? "SecretEncryption" : "Success", started: started);
                }
            }

            var key = await shared.Ready.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (key == null)
            {
                return SecretFailure.Of<PinnedKey>("SecretEncryption");
            }

            pinned = true;
            return Result<PinnedKey>.Success(new(key, () => this.Release(binding, shared)));
        }
        finally
        {
            if (!pinned)
            {
                this.Release(binding, shared);
            }
        }
    }

    private void Release(Binding binding, SharedKey shared)
    {
        lock (this.active)
        {
            if (--shared.Users == 0)
            {
                this.active.Remove(binding);
                // Only material allocated by this provider is owned here. Never clear a custom provider's buffer.
                if (shared.Material is { } material
                    && MemoryMarshal.TryGetArray(material.Key, out var bytes))
                {
                    CryptographicOperations.ZeroMemory(bytes.AsSpan());
                }
            }
        }
    }

    private static Result<T> Failure<T>(IResult result) => SecretFailure.Code(result) switch
    {
        "SecretMissing" or "SecretUnavailable" => SecretFailure.Of<T>("SecretEncryption"),
        var code => SecretFailure.Of<T>(code)
    };

    private sealed record Binding(int Format, string Id, string Revision, string Fingerprint, string Hash, string Name, long Generation);

    private sealed class SharedKey
    {
        public int Users;

        public EncryptionKeyMaterial Material;

        public readonly TaskCompletionSource<EncryptionKeyMaterial> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
