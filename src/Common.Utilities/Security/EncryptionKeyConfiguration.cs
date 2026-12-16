namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;

/// <summary>Reads the opt-in setting and active and historical keys for a content encryption feature.</summary>
/// <example><code>var settings = EncryptionKeyConfiguration.Read(configuration.GetSection("BlobStorage:Encryption"));</code></example>
public sealed class EncryptionKeyConfiguration
{
    private EncryptionKeyConfiguration(bool? enabled, IEncryptionKeyProvider keyProvider)
    {
        this.Enabled = enabled;
        this.KeyProvider = keyProvider;
    }

    /// <summary>Gets the configured write switch, or null when the feature should apply its default.</summary>
    /// <example><code>var encryptWrites = settings.Enabled ?? false;</code></example>
    public bool? Enabled { get; }

    /// <summary>Gets the configured active and historical keys, or null when the host supplies a provider.</summary>
    /// <example><code>var active = await settings.KeyProvider.GetActiveKeyAsync(cancellationToken);</code></example>
    public IEncryptionKeyProvider KeyProvider { get; }

    /// <summary>Creates feature encryption settings from an active key and raw 32-byte keys indexed by ID.</summary>
    /// <example><code>var settings = EncryptionKeyConfiguration.Create(true, "current", keys);</code></example>
    public static EncryptionKeyConfiguration Create(bool enabled, string activeKeyId, IReadOnlyDictionary<string, byte[]> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Values.Any(key => key?.Length != EncryptionHelper.Aes256KeySizeBytes))
            throw new ArgumentException("Each encryption key must contain 32 bytes.", nameof(keys));

        return new(enabled, new DictionaryEncryptionKeyProvider(activeKeyId, keys));
    }

    /// <summary>Reads Enabled, ActiveKeyId, and Base64-encoded 32-byte values under Keys.</summary>
    /// <example><code>var settings = EncryptionKeyConfiguration.Read(configuration.GetSection("Notifications:Encryption"));</code></example>
    public static EncryptionKeyConfiguration Read(IConfigurationSection section) => Read(section, null);

    internal static EncryptionKeyConfiguration Read(IConfigurationSection section, bool? enabled)
    {
        if (section is null) return new(null, null);

        if (enabled == null && section["Enabled"] is { } value)
        {
            if (!bool.TryParse(value, out var parsed))
                throw new InvalidOperationException($"{section.Path}:Enabled must be true or false.");
            enabled = parsed;
        }

        var activeKeyId = section["ActiveKeyId"];
        var configuredKeys = section.GetSection("Keys");
        if (activeKeyId is null && !configuredKeys.Exists()) return new(enabled, null);

        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in configuredKeys.GetChildren())
        {
            var key = new byte[EncryptionHelper.Aes256KeySizeBytes];
            if (entry.Value is null || !Convert.TryFromBase64String(entry.Value, key, out var length) || length != key.Length)
                throw new InvalidOperationException($"Every {configuredKeys.Path} value must decode from Base64 to 32 bytes.");
            keys.Add(entry.Key, key);
        }

        if (string.IsNullOrWhiteSpace(activeKeyId) || !keys.ContainsKey(activeKeyId))
            throw new InvalidOperationException($"{section.Path}:ActiveKeyId must identify an entry in {configuredKeys.Path}.");

        return new(enabled, new DictionaryEncryptionKeyProvider(activeKeyId, keys));
    }
}
