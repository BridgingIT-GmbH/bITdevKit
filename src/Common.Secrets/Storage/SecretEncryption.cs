namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Shares the selected store's encryption policy with the Secrets services.</summary>
/// <example><code>var enabled = store.Encryption.Enabled;</code></example>
internal interface ISecretEncryptionStore
{
    /// <summary>Gets the same encryption policy used for named values.</summary>
    /// <example><code>var ready = store.Encryption.CheckReady();</code></example>
    SecretEncryption Encryption { get; }
}

/// <summary>Authenticates stored content and its immutable metadata using the shared keyed envelope.</summary>
/// <example><code>var result = await store.Encryption.UnprotectAsync(stored, token);</code></example>
public sealed class SecretEncryption
{
    private readonly string storeId;
    private readonly IEncryptionKeyProvider provider;
    private readonly bool valid;
    internal readonly CertificateEncryptionKeyProvider Certificates;
    internal readonly string CertificateName;

    /// <summary>Resolves and validates a key source without reading any managed secret.</summary>
    /// <example><code>var encryption = new SecretEncryption(services, db.Options, "shipping");</code></example>
    public SecretEncryption(IServiceProvider services, ManagedSecretsOptions options, string storeId)
        : this(services, options, storeId, null)
    {
    }

    private SecretEncryption(SecretEncryption source, ISecretKeyRepository repository)
    {
        this.storeId = source.storeId;
        this.Enabled = source.Enabled;
        this.valid = source.valid;
        this.Certificates = source.Certificates.ForRepository(repository);
        this.CertificateName = source.CertificateName;
    }

    internal SecretEncryption ForRepository(ISecretKeyRepository repository) =>
        this.Certificates == null ? this : new SecretEncryption(this, repository);

    internal SecretEncryption(IServiceProvider services, ManagedSecretsOptions options, string storeId, ISecretKeyRepository repository,
        bool warnOnPlaintext = true)
    {
        this.storeId = storeId;
        var logger = services.GetService<ILogger<SecretEncryption>>();
        try
        {
            if (options.CertificateName != null && repository != null && !options.Conflict)
            {
                this.Certificates = new CertificateEncryptionKeyProvider(services, storeId, options, repository);
                this.CertificateName = options.CertificateName;
            }

            var configuration = options.Resolve == null && options.CertificateName == null ? ReadKeys(options.Section, options.Enabled) : null;
            this.provider = options.Resolve == null ? configuration?.KeyProvider : options.Resolve(services);
            // Preserve an explicit requirement even when an empty development key set has no provider.
            var requested = options.Enabled ?? configuration?.Enabled ?? options.Section?.GetValue<bool?>("Enabled");
            this.Enabled = requested != false && (this.provider != null || this.Certificates != null);
            this.valid = !options.Conflict && (options.CertificateName == null || this.Certificates != null)
                && options.VersionLimit > 0 && options.BatchSize > 0 && options.MaxBatches > 0
                && options.Interval > TimeSpan.Zero && options.Interval.TotalMilliseconds < uint.MaxValue
                && options.RecoveryPeriod > TimeSpan.Zero
                && (this.Enabled || requested != true);
        }
        catch (Exception)
        {
            this.valid = false;
        }

        if (!this.valid)
        {
            logger?.LogError("[Secrets] invalid store encryption or maintenance configuration");
        }
        else if (!this.Enabled && warnOnPlaintext)
        {
            logger?.LogWarning("[Secrets] encryption disabled for development storage");
        }
    }

    /// <summary>Indicates whether new values require encryption.</summary>
    /// <example><code>var enabled = store.Encryption.Enabled;</code></example>
    public bool Enabled { get; }

    /// <summary>Generates a new 256-bit master key encoded for Secrets:Encryption:Keys. Store it once and reuse it across host restarts.</summary>
    /// <example><code>var key = SecretEncryption.GenerateMasterKey();</code></example>
    public static string GenerateMasterKey()
    {
        var key = EncryptionHelper.GenerateAesKey();
        try
        {
            return Convert.ToBase64String(key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Checks configuration without opening the database or resolving a key.</summary>
    /// <example><code>var valid = store.Encryption.CheckReady();</code></example>
    public Result CheckReady() => this.valid ? Result.Success() : SecretFailure.Of("ConfigurationError");

    /// <summary>Converts one logical version to its persisted representation.</summary>
    /// <example><code>var stored = await encryption.ProtectAsync(value, token);</code></example>
    public Task<Result<StoredSecret>> ProtectAsync(SecretRecord value, CancellationToken cancellationToken = default) =>
        this.ProtectAsync(value, null, cancellationToken);

    internal async Task<Result<StoredSecret>> ProtectAsync(SecretRecord value, PinnedKey batchKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.valid)
        {
            return SecretFailure.Of<StoredSecret>("ConfigurationError");
        }

        var bytes = value.Reveal();
        try
        {
            if (!this.Enabled)
            {
                return Result<StoredSecret>.Success(new(value.Info, bytes, false, null));
            }

            var resolved = await this.ResolveAsync(null, cancellationToken, batchKey);
            if (resolved.IsFailure)
            {
                return Result<StoredSecret>.Failure(resolved);
            }

            using var key = resolved.Value;
            var envelope = await EncryptionHelper.EncryptAsync(bytes, key, this.Purpose(value.Info), cancellationToken);
            return Result<StoredSecret>.Success(new(value.Info, envelope, true, key.KeyId));
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return SecretFailure.Of<StoredSecret>("SecretEncryption");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Loads a retained version using its recorded format and key, rejecting plaintext when encryption is active.</summary>
    /// <example><code>var value = await encryption.UnprotectAsync(stored, token);</code></example>
    public Task<Result<SecretRecord>> UnprotectAsync(StoredSecret item, CancellationToken cancellationToken = default) =>
        this.DecodeAsync(item, false, cancellationToken);

    internal async Task<Result<string>> TransformStringAsync(string input, string purpose, string keyId, CancellationToken token)
    {
        var resolved = await this.ResolveAsync(keyId, token);
        if (resolved.IsFailure)
        {
            return Result<string>.Failure(resolved);
        }

        using var key = resolved.Value;
        try
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
            writer.Write(this.storeId);
            writer.Write(purpose);
            var context = "secrets-app:v1:" + Convert.ToBase64String(buffer.ToArray());
            var value = keyId == null
                ? await EncryptionHelper.EncryptAsync(input, key, context, token)
                : await EncryptionHelper.DecryptAsync(input, key, context, token);
            return Result<string>.Success(value);
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return SecretFailure.Of<string>("SecretEncryption");
        }
    }

    // A certificate store has one key for the whole page. Raw-key stores may have a different ID on every row.
    internal Task<Result<PinnedKey>> PinReadBatchAsync(IReadOnlyList<StoredSecret> items, CancellationToken token)
    {
        if (this.Certificates == null || items.FirstOrDefault(item => item.Encrypted) is not { } encrypted)
        {
            return Task.FromResult(Result<PinnedKey>.Success(null));
        }

        // A null ID would request provisioning. A read must never initialize the key slot.
        var id = encrypted.KeyId;
        return string.IsNullOrWhiteSpace(id) || items.Any(item => item.Encrypted && item.KeyId != id)
            ? Task.FromResult(SecretFailure.Of<PinnedKey>("SecretEncryption"))
            : this.ResolveAsync(id, token);
    }

    // A missing wrapper after preflight or a previous page must never trigger replacement key creation.
    internal Task<Result<PinnedKey>> PinMigrationBatchAsync(string targetId, CancellationToken token) =>
        this.ResolveAsync(this.Certificates == null ? null : targetId, token, migration: true);

    private async Task<Result<PinnedKey>> ResolveAsync(string keyId, CancellationToken token, IEncryptionKeyProvider keySource = null, bool migration = false)
    {
        using var scope = LookupChain.Enter("SecretEncryption", this.storeId);
        if (scope == null)
        {
            return SecretFailure.Of<PinnedKey>("CircularDependency");
        }

        try
        {
            if (this.Certificates != null && keySource == null)
            {
                return await this.Certificates.ResolveAsync(keyId, migration, token);
            }

            var source = keySource ?? this.provider;
            var material = keyId == null ? await source.GetActiveKeyAsync(token) : await source.GetKeyAsync(keyId, token);
            return material?.Key.Length == EncryptionHelper.Aes256KeySizeBytes && (keyId == null || material.KeyId == keyId)
                ? Result<PinnedKey>.Success(new(material))
                : SecretFailure.Of<PinnedKey>("SecretEncryption");
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return SecretFailure.Of<PinnedKey>("SecretEncryption");
        }
    }

    internal async Task<Result<SecretRecord>> DecodeAsync(StoredSecret item, bool migration, CancellationToken token, IEncryptionKeyProvider keySource = null)
    {
        token.ThrowIfCancellationRequested();
        if (!this.valid || !item.Encrypted && (this.Enabled && !migration || item.KeyId != null))
        {
            return SecretFailure.Of<SecretRecord>("SecretEncryption");
        }

        byte[] plaintext = null;
        try
        {
            if (item.Encrypted)
            {
                if (string.IsNullOrWhiteSpace(item.KeyId))
                {
                    return SecretFailure.Of<SecretRecord>("SecretEncryption");
                }

                var resolved = await this.ResolveAsync(item.KeyId, token, keySource);
                if (resolved.IsFailure)
                {
                    return Result<SecretRecord>.Failure(resolved);
                }

                using var key = resolved.Value;
                plaintext = await EncryptionHelper.DecryptAsync(item.GetPayload(), key, this.Purpose(item.Info), token);
            }
            else
            {
                plaintext = item.GetPayload();
            }

            return Result<SecretRecord>.Success(new(item.Info, plaintext));
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return SecretFailure.Of<SecretRecord>("SecretEncryption");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static EncryptionKeyConfiguration ReadKeys(IConfigurationSection section, bool? enabled)
    {
        if (section == null)
        {
            return null;
        }

        var keys = section.GetSection("Keys").GetChildren().ToArray();
        if (keys.Length > 0 && keys.All(entry => entry.Value != null && string.IsNullOrWhiteSpace(entry.Value))
            || keys.Length == 0 && string.IsNullOrWhiteSpace(section["ActiveKeyId"]))
        {
            return null;
        }

        return EncryptionKeyConfiguration.Read(section, enabled);
    }

    private string Purpose(SecretInfo info)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        // BinaryWriter prefixes each UTF-8 string by its encoded length.
        writer.Write(this.storeId);
        writer.Write(SecretNames.Normalize(info.Name));
        writer.Write(info.Version);
        writer.Write(info.ContentType != null);
        writer.Write(info.ContentType ?? "");
        writer.Write(info.IsBinary ? "binary" : "utf-8");
        writer.Write(info.IsSecret);
        return "secrets:v1:" + Convert.ToBase64String(buffer.ToArray());
    }

    /// <summary>Limits the keyed helper to the verified key for this operation.</summary>
    /// <example><code>using var key = resolved.Value;</code></example>
    public sealed class PinnedKey(EncryptionKeyMaterial material, Action release = null) : IEncryptionKeyProvider, IDisposable
    {
        private Action onDispose = release;

        /// <summary>Returns the key ID stored with the encrypted payload.</summary>
        /// <example><code>var id = key.KeyId;</code></example>
        public string KeyId => material.KeyId;

        /// <summary>Releases the operation's interest in the key.</summary>
        /// <example><code>key.Dispose();</code></example>
        public void Dispose() => Interlocked.Exchange(ref this.onDispose, null)?.Invoke();

        /// <inheritdoc />
        /// <example><code>using var key = resolved.Value;</code></example>
        public ValueTask<EncryptionKeyMaterial> GetActiveKeyAsync(CancellationToken cancellationToken) => ValueTask.FromResult(material);

        /// <inheritdoc />
        /// <example><code>using var key = resolved.Value;</code></example>
        public ValueTask<EncryptionKeyMaterial> GetKeyAsync(string keyId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(material.KeyId == keyId ? material : null);
    }
}
