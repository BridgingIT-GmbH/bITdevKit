namespace BridgingIT.DevKit.Common;

/// <summary>Captures metadata about a local key lookup without retaining the value.</summary>
/// <example><code>var age = status.Keys.First().Age;</code></example>
public sealed record SecretKeyStatus(string Name, bool Cached, TimeSpan? RemainingLifetime, DateTimeOffset? RefreshedAt,
    string Outcome, IReadOnlyList<string> Consumers, TimeSpan? Age = null);

/// <summary>Describes provider availability independently of individual lookup outcomes.</summary>
/// <example><code>var health = status.Health;</code></example>
public sealed record SecretStatus(string Provider, bool AllowSecretOperations, SecretCapabilities Capabilities, string Health,
    DateTimeOffset? CheckedAt, string Failure, IReadOnlyList<SecretKeyStatus> Keys, bool CacheEnabled, bool ConfigurationError)
{
    /// <summary>Gets the effective managed protection mode, or null for a provider that manages its own storage.</summary>
    /// <example><code>var mode = status.EncryptionMode;</code></example>
    public string EncryptionMode { get; init; }

    /// <summary>Gets whether this provider is configured to encrypt application strings. Each call still checks readiness.</summary>
    /// <example><code>var enabled = status.StringEncryptionEnabled;</code></example>
    public bool StringEncryptionEnabled { get; init; }

    /// <summary>Gets the logical name of the current wrapping certificate.</summary>
    /// <example><code>var name = status.EncryptionCertificate;</code></example>
    public string EncryptionCertificate { get; init; }

    /// <summary>Gets the last local observation without loading a certificate or unwrapping a key.</summary>
    /// <example><code>var state = status.RewrapStatus;</code></example>
    public string RewrapStatus { get; init; }
}

/// <summary>Reads local metadata without resolving credentials or issuing health probes.</summary>
/// <example><code>var current = provider.GetStatus();</code></example>
public sealed class SecretStatusProvider(SecretRuntime runtime, SecretCache cache, TimeProvider clock, IEnumerable<SecretConsumer> consumers,
    IEnumerable<ISecretConsumerSource> consumerSources)
{
    private Probe latest = new("Not checked", null, null);

    /// <summary>Returns a copy of the current health and lookup observations.</summary>
    /// <example><code>var status = provider.GetStatus();</code></example>
    public SecretStatus GetStatus()
    {
        var probe = Volatile.Read(ref this.latest);
        var keys = cache.Snapshot().ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in consumers.Concat(consumerSources.SelectMany(source => source.GetConsumers())).GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            var key = keys.GetValueOrDefault(group.Key) ?? new SecretKeyStatus(group.Key, false, null, null, "Not checked", []);
            keys[group.Key] = key with { Consumers = group.Select(item => $"{item.Feature}/{item.Name}").Distinct().ToArray() };
        }

        var encryption = runtime.Encryption;
        var invalid = runtime.Store == null || encryption?.CheckReady().IsFailure == true;
        return new(runtime.Kind, runtime.Writes, runtime.Capabilities, probe.Health, probe.CheckedAt, probe.Reason, keys.Values.ToArray(),
            runtime.Cache.Enabled, invalid)
        {
            EncryptionMode = invalid || encryption == null ? null : !encryption.Enabled ? "Plaintext"
                : encryption.Certificates != null ? "Certificate" : "Master key",
            StringEncryptionEnabled = !invalid && encryption?.Enabled == true,
            EncryptionCertificate = invalid ? null : encryption?.CertificateName,
            RewrapStatus = encryption?.Certificates?.status
        };
    }

    internal string RecordHealth(string health, string reason) =>
        Interlocked.Exchange(ref this.latest, new(health, clock.GetUtcNow(), reason)).Health;

    private sealed record Probe(string Health, DateTimeOffset? CheckedAt, string Reason);
}
