namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Contributes the host's provider selection and policy. Multiple modules are merged at resolution.</summary>
/// <example><code>services.AddSecrets(s => s.WithEnvironment("MYAPP_"));</code></example>
public sealed class SecretsBuilder
{
    private readonly List<Registration> registrations = [];
    private readonly OptionsPatch patch = new();

    internal SecretsBuilder(IServiceCollection services, IConfiguration configuration)
    {
        this.Services = services;
        this.Configuration = configuration;
    }

    /// <summary>Gets the host collection for optional storage adapters.</summary>
    /// <example><code>builder.Services.AddSingleton&lt;PartnerStore&gt;();</code></example>
    public IServiceCollection Services { get; }

    /// <summary>Gets the optional configuration root passed to AddSecrets.</summary>
    /// <example><code>var section = builder.Configuration?.GetSection("Secrets");</code></example>
    public IConfiguration Configuration { get; }

    /// <summary>Enables or explicitly disables management writes for the whole store.</summary>
    /// <example><code>builder.AllowSecretOperations(false);</code></example>
    public SecretsBuilder AllowSecretOperations(bool enabled = true)
    {
        this.patch.Set("AllowSecretOperations", enabled);
        return this;
    }

    /// <summary>Selects value reads and store mutations for DevKit Auditing. This grants no write access.</summary>
    /// <example><code>services.AddSecrets(s => s.WithInMemory().WithAuditing(reads: false));</code></example>
    public SecretsBuilder WithAuditing(bool reads = true, bool writes = true)
    {
        this.Services.AddSingleton(sp => new SecretAudit(sp.GetRequiredService<IServiceScopeFactory>(), reads, writes));
        return this;
    }

    /// <summary>Overrides local value caching. Cache settings do not affect the configuration snapshot.</summary>
    /// <example><code>builder.WithCache(c => c.Enabled(false));</code></example>
    public SecretsBuilder WithCache(Action<SecretCacheBuilder> configure)
    {
        var cache = new SecretCacheBuilder();
        configure(cache);
        this.patch.Merge("Cache", cache.Patch);
        return this;
    }

    /// <summary>Scopes lookups to the supplied configuration section.</summary>
    /// <example><code>builder.WithConfiguration(configuration.GetSection("Credentials"));</code></example>
    public SecretsBuilder WithConfiguration(IConfigurationSection section)
    {
        this.registrations.Add(new("Configuration", (section?.Path, section?.GetReloadToken()), _ => LocalSecretSources.Configuration(section), null));
        return this;
    }

    /// <summary>Scopes lookups to a named section without treating values as references.</summary>
    /// <example><code>builder.WithConfiguration(configuration, "Credentials");</code></example>
    public SecretsBuilder WithConfiguration(IConfiguration configuration, string section) =>
        this.WithConfiguration(configuration?.GetSection(section));

    /// <summary>Reads environment variables only under the given nonempty prefix.</summary>
    /// <example><code>builder.WithEnvironment("CREDENTIAL_");</code></example>
    public SecretsBuilder WithEnvironment(string prefix) =>
        this.WithStore("Environment", _ => LocalSecretSources.Environment(prefix), identity: prefix);

    /// <summary>Reads individual files under a trusted directory. Binary mode returns exact bytes.</summary>
    /// <example><code>builder.WithFiles("/run/credentials");</code></example>
    public SecretsBuilder WithFiles(string directory, bool binary = false) =>
        this.WithStore("Files", _ => LocalSecretSources.Files(directory, binary), TimeSpan.FromMinutes(1), $"{directory}/{binary}");

    /// <summary>Provides an isolated, writable map of initial text values, copied per host.</summary>
    /// <example><code>builder.WithInMemory(new Dictionary&lt;string, string&gt; { ["shipping"] = value });</code></example>
    public SecretsBuilder WithInMemory(IReadOnlyDictionary<string, string> values = null) =>
        this.WithInMemory(values, null);

    /// <summary>Creates an empty, isolated store with optional encryption.</summary>
    /// <example><code>builder.WithInMemory(memory => memory.WithEncryption());</code></example>
    public SecretsBuilder WithInMemory(Action<InMemorySecretsBuilder> configure) =>
        this.AddMemory([], null, configure);

    /// <summary>Copies text seeds into a separate store per host and applies the selected encryption policy.</summary>
    /// <example><code>builder.WithInMemory(values, memory => memory.WithEncryption());</code></example>
    public SecretsBuilder WithInMemory(IReadOnlyDictionary<string, string> values, Action<InMemorySecretsBuilder> configure) =>
        this.AddMemory(values?.Select(pair => SecretRecord.FromText(pair.Key, pair.Value)), values, configure);

    /// <summary>Provides text and binary entries with metadata.</summary>
    /// <example><code>builder.WithInMemory([new SecretRecord(new("shipping", IsBinary: true), bytes)]);</code></example>
    public SecretsBuilder WithInMemory(IEnumerable<SecretRecord> values) => this.WithInMemory(values, null);

    /// <summary>Seeds text or binary entries with metadata and applies the selected encryption policy.</summary>
    /// <example><code>builder.WithInMemory([record], memory => memory.WithEncryptionCertificate("test"));</code></example>
    public SecretsBuilder WithInMemory(IEnumerable<SecretRecord> values, Action<InMemorySecretsBuilder> configure) =>
        this.AddMemory(values, values, configure);

    /// <summary>Resolves all names with the same asynchronous factory and optional availability probe.</summary>
    /// <example><code>builder.WithFactory((sp, name, ct) => sp.GetRequiredService&lt;Store&gt;().ReadAsync(name, ct));</code></example>
    public SecretsBuilder WithFactory(Func<IServiceProvider, string, CancellationToken, Task<Result<SecretRecord>>> read,
        Func<IServiceProvider, CancellationToken, Task<Result>> probe = null)
    {
        this.registrations.Add(new("Factory", (read, probe), sp => LocalSecretSources.Factory(sp, read, probe), null));
        return this;
    }

    /// <summary>Selects a custom store resolved from the host or created with its dependencies.</summary>
    /// <example><code>builder.WithProvider&lt;PartnerStore&gt;();</code></example>
    public SecretsBuilder WithProvider<TStore>() where TStore : class, ISecretStore =>
        this.WithStore("Custom", ActivatorUtilities.GetServiceOrCreateInstance<TStore>, identity: typeof(TStore).AssemblyQualifiedName);

    /// <summary>Selects an adapter. Use a stable, non-secret identity to distinguish scopes of the same kind.</summary>
    /// <example><code>builder.WithStore("Custom", sp => new PartnerStore(sp), identity: "partner");</code></example>
    public SecretsBuilder WithStore(string kind, Func<IServiceProvider, ISecretStore> factory, TimeSpan? defaultCacheLifetime = null, string identity = null)
    {
        this.registrations.Add(new(kind, (object)identity ?? factory, factory, defaultCacheLifetime));
        return this;
    }

    /// <summary>Installs the shared transaction, encryption and retention policy over a database adapter.</summary>
    /// <example><code>builder.WithManagedStore("LiteDb", sp => new Store(sp), options, "local");</code></example>
    public SecretsBuilder WithManagedStore(string kind, Func<IServiceProvider, IManagedSecretRepository> factory, ManagedSecretsOptions options, string identity)
    {
        options.RegisterCertificates(this.Services);
        this.Services.AddBackgroundWorker<SecretsRetentionWorker, SecretsRetentionWorker>();
        this.registrations.Add(new(kind, identity, sp =>
        {
            var repository = factory(sp);
            var encryption = new SecretEncryption(sp, options, $"{kind}/{identity}", repository as ISecretKeyRepository);
            return new ManagedSecretStore(repository, options, encryption, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<SecretTelemetry>());
        }, TimeSpan.FromMinutes(1), options));
        return this;
    }

    internal static SecretRuntime Resolve(IServiceProvider services, IEnumerable<SecretsBuilder> contributions)
    {
        var modules = contributions.ToArray();
        var choices = modules.SelectMany(module => module.registrations).ToArray();
        var registration = choices.DistinctBy(item => (item.Kind, item.Identity)).SingleOrDefault();
        if (choices.Any(choice => (choice.Managed == null) != (registration.Managed == null)
            || choice.Managed != null && !choice.Managed.SameProtection(registration.Managed)))
        {
            return null;
        }

        var section = GetConfiguration(services, modules);
        registration ??= section?["Provider"]?.ToUpperInvariant() switch
        {
            "CONFIGURATION" => new("Configuration", null, _ => LocalSecretSources.Configuration(section.GetSection("Values")), null),
            "ENVIRONMENT" => new("Environment", null, _ => LocalSecretSources.Environment(section["Prefix"]), null),
            "FILES" => new("Files", null, _ => LocalSecretSources.Files(section["Directory"], false), TimeSpan.FromMinutes(1)),
            "INMEMORY" => new("InMemory", null, sp => LocalSecretSources.Memory(sp,
                section.GetSection("Values").GetChildren().Select(child => SecretRecord.FromText(child.Key, child.Value)),
                sp.GetRequiredService<MemoryDefaults>().Options), null),
            _ => null
        };
        if (registration == null)
        {
            return null;
        }

        var defaults = new Settings();
        defaults.Cache.Enabled = registration.Lifetime > TimeSpan.Zero;
        defaults.Cache.Lifetime = registration.Lifetime ?? TimeSpan.FromMinutes(1);
        // Never bind provider-specific sections, seed payloads or key material into generic options.
        using var common = new ConfigurationManager();
        foreach (var path in new[] { "AllowSecretOperations", "Cache:Enabled", "Cache:Lifetime", "Cache:MaxEntries", "Cache:MaxBytes" })
        {
            if (section?[path] is { } configured)
            {
                common[path] = configured;
            }
        }

        var settings = IntegrationSettings.Resolve(defaults, common, modules.Select(module => module.patch).ToArray());
        if (settings.IsFailure || settings.Value.Cache is not { MaxEntries: > 0, MaxBytes: > 0 } cache || cache.Lifetime <= TimeSpan.Zero)
        {
            return null;
        }

        var store = registration.Factory(services);
        return store == null ? null : new(registration.Kind, settings.Value.AllowSecretOperations, store, cache);
    }

    internal static void RegisterMemoryDefaults(IServiceCollection services)
    {
        // Resolve configuration-only requirements after all modules have contributed, without loading the store.
        services.AddSingleton(sp =>
        {
            var modules = sp.GetServices<SecretsBuilder>().ToArray();
            if (modules.Any(module => module.registrations.Count != 0))
            {
                return new MemoryDefaults(null);
            }

            try
            {
                var section = GetConfiguration(sp, modules);
                if (!string.Equals(section?["Provider"], "InMemory", StringComparison.OrdinalIgnoreCase))
                {
                    return new MemoryDefaults(null);
                }

                var memory = new InMemorySecretsBuilder(section.GetSection("Encryption"));
                memory.Configure();
                memory.Options.BindCertificate();
                return new MemoryDefaults(memory.Options);
            }
            catch (Exception)
            {
                // Invalid Secrets configuration must not interrupt unrelated certificate registrations.
                return new MemoryDefaults(new ManagedSecretsOptions { Conflict = true });
            }
        });
        services.AddSingleton<CertificateRequirementSource>(sp =>
            () => sp.GetRequiredService<MemoryDefaults>().Options?.CertificateRequirements() ?? []);
    }

    private static IConfigurationSection GetConfiguration(IServiceProvider services, SecretsBuilder[] modules) =>
        GetSection(modules.Select(module => module.Configuration).Where(c => c != null).Distinct().SingleOrDefault()
            ?? services.GetService<IConfiguration>());

    private static IConfigurationSection GetSection(IConfiguration configuration) =>
        configuration is IConfigurationSection { Key: "Secrets" } section ? section : configuration?.GetSection("Secrets");

    private SecretsBuilder AddMemory(IEnumerable<SecretRecord> values, object identity, Action<InMemorySecretsBuilder> configure)
    {
        var section = GetSection(this.Configuration);
        var configured = section?["Provider"];
        var useSettings = configure != null || configured == null || string.Equals(configured, "InMemory", StringComparison.OrdinalIgnoreCase);
        var memory = new InMemorySecretsBuilder(useSettings ? section?.GetSection("Encryption") : null);
        configure?.Invoke(memory);
        memory.Configure();
        var options = memory.Options;
        options.RegisterCertificates(this.Services);
        this.registrations.Add(new("InMemory", identity, sp => LocalSecretSources.Memory(sp, values ?? [], options), null, options));
        return this;
    }

    private sealed record MemoryDefaults(ManagedSecretsOptions Options);

    private sealed record Registration(string Kind, object Identity, Func<IServiceProvider, ISecretStore> Factory, TimeSpan? Lifetime,
        ManagedSecretsOptions Managed = null);

    private sealed class Settings
    {
        /// <summary>Controls authorization for the whole store.</summary>
        /// <example><code>settings.AllowSecretOperations = false;</code></example>
        public bool AllowSecretOperations { get; set; }

        /// <summary>Sets the single host cache budget.</summary>
        /// <example><code>settings.Cache.Enabled = true;</code></example>
        public SecretCacheOptions Cache { get; set; } = new();
    }
}

/// <summary>Configures absolute expiry and memory bounds for retained successes.</summary>
/// <example><code>builder.WithCache(c => c.Enabled().WithLifetime(TimeSpan.FromMinutes(1)));</code></example>
public sealed class SecretCacheBuilder
{
    internal readonly OptionsPatch Patch = new();

    /// <summary>Controls value retention independently of in-flight read sharing.</summary>
    /// <example><code>cache.Enabled(false);</code></example>
    public SecretCacheBuilder Enabled(bool enabled = true)
    {
        this.Patch.Set("Enabled", enabled);
        return this;
    }

    /// <summary>Sets the maximum age of a cached value.</summary>
    /// <example><code>cache.WithLifetime(TimeSpan.FromMinutes(2));</code></example>
    public SecretCacheBuilder WithLifetime(TimeSpan lifetime)
    {
        this.Patch.Set("Lifetime", lifetime);
        return this;
    }

    /// <summary>Bounds the number of entries and combined payload size in bytes.</summary>
    /// <example><code>cache.WithLimits(100, 1024 * 1024);</code></example>
    public SecretCacheBuilder WithLimits(int maxEntries, long maxBytes)
    {
        this.Patch.Set("MaxEntries", maxEntries);
        this.Patch.Set("MaxBytes", maxBytes);
        return this;
    }
}

/// <summary>Describes value cache settings for a single host.</summary>
/// <example><code>var options = new SecretCacheOptions { Enabled = false };</code></example>
public sealed class SecretCacheOptions
{
    /// <summary>Gets or sets the retention switch.</summary>
    /// <example><code>options.Enabled = true;</code></example>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the maximum age measured from the provider read.</summary>
    /// <example><code>options.Lifetime = TimeSpan.FromMinutes(2);</code></example>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets the number of retained successes.</summary>
    /// <example><code>options.MaxEntries = 100;</code></example>
    public int MaxEntries { get; set; } = 1024;

    /// <summary>Gets or sets the combined retained payload byte budget.</summary>
    /// <example><code>options.MaxBytes = 1024 * 1024;</code></example>
    public long MaxBytes { get; set; } = 16 * 1024 * 1024;
}
