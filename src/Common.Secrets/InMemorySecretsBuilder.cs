namespace BridgingIT.DevKit.Common;

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Configures optional encryption for a disposable in-memory Secrets store.</summary>
/// <example><code>services.AddSecrets(s => s.WithInMemory(memory => memory.WithEncryption()));</code></example>
public sealed class InMemorySecretsBuilder
{
    internal readonly ManagedSecretsOptions Options = new();

    internal InMemorySecretsBuilder(IConfigurationSection section)
    {
        this.Options.Section = section;
    }

    /// <summary>Enables encryption with supplied keys, configured keys or a fresh key for this host.</summary>
    /// <example><code>memory.WithEncryption(true, "current", keys);</code></example>
    public InMemorySecretsBuilder WithEncryption(bool enabled = true, string activeKeyId = null, IReadOnlyDictionary<string, byte[]> keys = null)
    {
        this.Options.SelectKeys(enabled, activeKeyId, keys);
        if (!enabled)
        {
            this.Options.Section = null;
        }

        return this;
    }

    /// <summary>Uses the host's independent key provider for stored values and application strings.</summary>
    /// <example><code>memory.WithEncryptionKeyProvider&lt;TestKeys&gt;();</code></example>
    public InMemorySecretsBuilder WithEncryptionKeyProvider<T>() where T : class, IEncryptionKeyProvider
    {
        this.Options.SelectKeyProvider<T>();
        return this;
    }

    /// <summary>Wraps a per-host master key with a named RSA certificate. Historical names allow rewrapping after renewal.</summary>
    /// <example><code>memory.WithEncryptionCertificate("current", "previous");</code></example>
    public InMemorySecretsBuilder WithEncryptionCertificate(string name, params string[] historicalNames)
    {
        this.Options.SelectCertificate(name, historicalNames);
        return this;
    }

    internal static void RegisterEphemeralKeys(IServiceCollection services) =>
        services.AddSingleton(_ => new EphemeralKeys());

    internal void Configure()
    {
        var options = this.Options;
        if (options.Enabled == false || options.Resolve != null || options.CertificateName != null)
        {
            return;
        }

        var section = options.Section;
        if (options.Enabled == null && section?["Enabled"] is { } flag)
        {
            if (!bool.TryParse(flag, out var enabled))
            {
                options.Conflict = true;
                return;
            }

            options.Enabled = enabled;
            if (!enabled)
            {
                options.Section = null;
                return;
            }
        }

        // A partial key or certificate configuration must never silently select a random replacement.
        if (section != null && (section.GetSection("Keys").Exists() || section.GetSection("ActiveKeyId").Exists()
            || section.GetSection("CertificateName").Exists() || section.GetSection("HistoricalCertificates").Exists()))
        {
            options.Enabled = true;
        }
        else if (options.Enabled == true)
        {
            options.SelectKeyProvider<EphemeralKeys>();
        }
    }

    private sealed class EphemeralKeys : IEncryptionKeyProvider, IDisposable
    {
        private const string KeyId = "ephemeral";
        private EncryptionKeyMaterial key = CreateKey();

        /// <inheritdoc />
        /// <example><code>var key = await provider.GetActiveKeyAsync(token);</code></example>
        public ValueTask<EncryptionKeyMaterial> GetActiveKeyAsync(CancellationToken cancellationToken = default) =>
            this.GetKeyAsync(KeyId, cancellationToken);

        /// <inheritdoc />
        /// <example><code>var key = await provider.GetKeyAsync(id, token);</code></example>
        public ValueTask<EncryptionKeyMaterial> GetKeyAsync(string keyId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(keyId == KeyId ? Volatile.Read(ref this.key) : null);
        }

        /// <summary>Clears the generated key when the service provider is disposed.</summary>
        /// <example><code>provider.Dispose();</code></example>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.key, null) is { } material && MemoryMarshal.TryGetArray(material.Key, out var bytes))
            {
                CryptographicOperations.ZeroMemory(bytes.AsSpan());
            }
        }

        private static EncryptionKeyMaterial CreateKey()
        {
            var bytes = RandomNumberGenerator.GetBytes(EncryptionHelper.Aes256KeySizeBytes);
            try
            {
                return new EncryptionKeyMaterial(KeyId, bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
