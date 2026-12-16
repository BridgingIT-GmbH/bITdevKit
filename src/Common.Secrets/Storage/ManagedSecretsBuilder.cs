namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Shares managed-store encryption, history and retention options across database adapters.</summary>
/// <example><code>services.AddSecrets(s => s.WithLiteDb(db => db.WithEncryption()));</code></example>
public abstract class ManagedSecretsBuilder<TSelf>(IConfiguration configuration = null)
    where TSelf : ManagedSecretsBuilder<TSelf>
{
    /// <summary>Gets the host-scoped settings to pass to the shared adapter.</summary>
    /// <example><code>builder.WithManagedStore(kind, factory, db.Options, identity);</code></example>
    public ManagedSecretsOptions Options { get; } = new();

    /// <summary>Reads Secrets:Encryption. Empty development settings allow plaintext unless encryption is explicitly enabled.</summary>
    /// <example><code>db.WithEncryption();</code></example>
    public TSelf WithEncryption()
    {
        this.Options.Section = configuration?.GetSection("Secrets:Encryption");
        return (TSelf)this;
    }

    /// <summary>Requires encrypted reads and writes when enabled. An explicit key set replaces all configured keys.</summary>
    /// <example><code>db.WithEncryption(true, "active", keys);</code></example>
    public TSelf WithEncryption(bool enabled, string activeKeyId = null, IReadOnlyDictionary<string, byte[]> keys = null)
    {
        this.WithEncryption();
        this.Options.SelectKeys(enabled, activeKeyId, keys);
        return (TSelf)this;
    }

    /// <summary>Uses the independent registered key provider instead of the configured key set.</summary>
    /// <example><code>db.WithEncryptionKeyProvider&lt;ExternalKeys&gt;();</code></example>
    public TSelf WithEncryptionKeyProvider<T>() where T : class, IEncryptionKeyProvider
    {
        this.Options.SelectKeyProvider<T>();
        return (TSelf)this;
    }

    /// <summary>Sets the maximum number of retained versions including current.</summary>
    /// <example><code>db.WithVersionLimit(5);</code></example>
    public TSelf WithVersionLimit(int limit)
    {
        this.Options.VersionLimit = limit;
        return (TSelf)this;
    }

    /// <summary>Sets the soft-delete period and bounds periodic cleanup.</summary>
    /// <example><code>db.WithRetention(TimeSpan.FromDays(7));</code></example>
    public TSelf WithRetention(TimeSpan recoveryPeriod, TimeSpan? interval = null, int batchSize = 100, int maxBatches = 10)
    {
        this.Options.RecoveryPeriod = recoveryPeriod;
        this.Options.Interval = interval ?? TimeSpan.FromMinutes(5);
        this.Options.BatchSize = batchSize;
        this.Options.MaxBatches = maxBatches;
        return (TSelf)this;
    }
}

/// <summary>Holds the selected adapter's private key source and maintenance policy.</summary>
/// <example><code>var options = db.Options;</code></example>
public sealed class ManagedSecretsOptions
{
    internal IConfigurationSection Section;
    internal Func<IServiceProvider, IEncryptionKeyProvider> Resolve;
    internal bool? Enabled;
    internal bool Conflict;
    internal Type ProviderType;
    internal string CertificateName;
    internal string[] History = [];

    internal void SelectKeys(bool enabled, string activeKeyId, IReadOnlyDictionary<string, byte[]> keys)
    {
        this.Conflict |= this.Enabled.HasValue && this.Enabled != enabled;
        this.Enabled = enabled;
        if (activeKeyId != null || keys != null)
        {
            this.Conflict |= this.Resolve != null || this.CertificateName != null;
            var snapshot = keys?.ToDictionary(pair => pair.Key, pair => pair.Value?.ToArray(), StringComparer.Ordinal);
            this.Resolve = _ => snapshot?.Count > 0 && snapshot.Values.All(key => key == null || key.Length == 0)
                ? null
                : EncryptionKeyConfiguration.Create(enabled, activeKeyId, snapshot).KeyProvider;
        }
    }

    internal void SelectKeyProvider<T>() where T : class, IEncryptionKeyProvider
    {
        this.Conflict |= this.CertificateName != null || this.Enabled == false
            || this.Resolve != null && this.ProviderType != typeof(T);
        this.ProviderType = typeof(T);
        this.Enabled = true;
        this.Resolve = ActivatorUtilities.GetServiceOrCreateInstance<T>;
    }

    internal void SelectCertificate(string name, string[] history, bool fromConfiguration = false)
    {
        history ??= [];
        this.Conflict |= string.IsNullOrWhiteSpace(name) || history.Any(string.IsNullOrWhiteSpace)
            || history.Contains(name, StringComparer.OrdinalIgnoreCase) || this.Resolve != null || !fromConfiguration && this.Enabled == false
            || this.CertificateName != null && (!string.Equals(this.CertificateName, name, StringComparison.OrdinalIgnoreCase)
                || !this.History.SequenceEqual(history, StringComparer.OrdinalIgnoreCase));
        this.CertificateName = name;
        this.History = history.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        this.Enabled ??= true;
    }

    internal void RegisterCertificates(IServiceCollection services)
    {
        this.BindCertificate();
        foreach (var requirement in this.CertificateRequirements())
        {
            services.AddSingleton(requirement);
        }
    }

    internal void BindCertificate()
    {
        if (this.Section != null && this.Resolve == null && this.CertificateName == null)
        {
            var history = this.Section.GetSection("HistoricalCertificates");
            var name = this.Section["CertificateName"];
            if (name != null || history.Exists() || this.Section.GetSection("CertificateName").Exists())
            {
                this.Conflict |= this.Section.GetSection("Keys").Exists() || this.Section["ActiveKeyId"] != null
                    || history.Value != null || this.Enabled == null && this.Section["Enabled"] is { } flag
                        && (!bool.TryParse(flag, out var enabled) || !enabled);
                this.SelectCertificate(name, history.GetChildren().Select(child => child.Value).ToArray(), fromConfiguration: true);
            }
        }
    }

    internal IEnumerable<CertificateRequirement> CertificateRequirements()
    {
        if (this.CertificateName == null || this.Conflict)
        {
            yield break;
        }

        yield return new CertificateRequirement(this.CertificateName, "Secrets:Encryption", CertificatePurpose.Encryption);
        yield return new CertificateRequirement(this.CertificateName, "Secrets:Encryption", CertificatePurpose.Decryption);
        foreach (var historical in this.History)
        {
            yield return new CertificateRequirement(historical, "Secrets:Encryption", CertificatePurpose.HistoricalDecryption);
        }
    }

    internal bool SameProtection(ManagedSecretsOptions other) =>
        this == other || !this.Conflict && !other.Conflict && this.Enabled == other.Enabled
            && string.Equals(this.CertificateName, other.CertificateName, StringComparison.OrdinalIgnoreCase)
            && this.History.SequenceEqual(other.History, StringComparer.OrdinalIgnoreCase)
            && (this.CertificateName != null || this.ProviderType != null && this.ProviderType == other.ProviderType
                || this.Resolve == null && other.Resolve == null && this.Section?.GetReloadToken() == other.Section?.GetReloadToken());

    internal int VersionLimit = 5;
    internal TimeSpan RecoveryPeriod = TimeSpan.FromDays(7);
    internal TimeSpan Interval = TimeSpan.FromMinutes(5);
    internal int BatchSize = 100;
    internal int MaxBatches = 10;
}
