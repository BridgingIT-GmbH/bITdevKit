// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

/// <summary>Selects relational Secrets storage in a context registered by the host.</summary>
/// <example><code>services.AddSecrets(s => s.WithEntityFramework&lt;AppDbContext&gt;());</code></example>
public static class SecretsBuilderExtensions
{
    /// <summary>Uses the application's existing schema with no import or seeding.</summary>
    /// <example><code>secrets.WithEntityFramework&lt;AppDbContext&gt;();</code></example>
    public static SecretsBuilder WithEntityFramework<TDbContext>(this SecretsBuilder builder)
        where TDbContext : DbContext, ISecretsContext => builder.WithEntityFramework<TDbContext>(builder.Configuration);

    /// <summary>Configures managed storage and optional initialization in code.</summary>
    /// <example><code>secrets.WithEntityFramework&lt;AppDbContext&gt;(ef => ef.WithVersionLimit(10));</code></example>
    public static SecretsBuilder WithEntityFramework<TDbContext>(this SecretsBuilder builder, Action<EntityFrameworkSecretsBuilder> configure)
        where TDbContext : DbContext, ISecretsContext => builder.WithEntityFramework<TDbContext>(builder.Configuration, configure);

    /// <summary>Supplies bootstrap settings for the options explicitly enabled by the application.</summary>
    /// <example><code>secrets.WithEntityFramework&lt;AppDbContext&gt;(configuration, ef => ef.WithEncryption().WithSeeds().WithConfigurationProvider());</code></example>
    public static SecretsBuilder WithEntityFramework<TDbContext>(this SecretsBuilder builder, IConfiguration configuration,
        Action<EntityFrameworkSecretsBuilder> configure = null)
        where TDbContext : DbContext, ISecretsContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var settings = new EntityFrameworkSecretsBuilder(configuration);
        configure?.Invoke(settings);
        if (!services.Any(x => x.ServiceType == typeof(EntityFrameworkSecretsProvider<TDbContext>)))
        {
            if (settings.Source is not null)
            {
                if (configuration is not IConfigurationBuilder root ||
                    settings.Import.Interval?.TotalMilliseconds is < 1 or > (uint.MaxValue - 1))
                {
                    return builder.WithStore("EntityFramework", sp =>
                    {
                        sp.GetRequiredService<ILogger<SecretsConfigurationProvider>>().LogError(
                            "[Secrets] configuration import requires a mutable configuration manager and a positive polling interval when enabled");
                        return null;
                    }, identity: typeof(TDbContext).FullName);
                }

                root.Add(settings.Source);
            }

            services.TryAddSingleton(sp => new SecretsDatabaseGate<TDbContext>(
                sp.GetService<IDatabaseReadyService>(), sp.GetService<ILogger<SecretsDatabaseGate<TDbContext>>>(),
                sp.GetRequiredService<TimeProvider>(), settings.Seeds.Count != 0));
            services.ConfigureDbContext<TDbContext>((sp, options) => sp.GetRequiredService<SecretsDatabaseGate<TDbContext>>().Configure(options));
            services.AddSingleton(sp => new EntityFrameworkSecretsProvider<TDbContext>(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<SecretsDatabaseGate<TDbContext>>(),
                settings.Options is { CertificateName: not null, Enabled: true }));
            services.AddSingleton(sp => new SecretsConfigurationRefresh<TDbContext>(
                settings, sp.GetRequiredService<EntityFrameworkSecretsProvider<TDbContext>>(),
                sp.GetRequiredService<SecretsDatabaseGate<TDbContext>>(), sp.GetService<ManagedSecretStore>(),
                sp.GetRequiredService<SecretChanges>(), sp.GetRequiredService<SecretTelemetry>(), sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<SecretsConfigurationRefresh<TDbContext>>>()));
            services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<SecretsConfigurationRefresh<TDbContext>>());
            if (settings.Source is not null)
            {
                services.AddSingleton<ISecretConfigurationRefresh>(sp => sp.GetRequiredService<SecretsConfigurationRefresh<TDbContext>>());
            }

            if (settings.SeedsRequested)
            {
                services.AddStartupTasks().WithTask<SecretsSeedStartupTask<TDbContext>>();
            }
        }

        return builder.WithManagedStore("EntityFramework", sp => sp.GetRequiredService<EntityFrameworkSecretsProvider<TDbContext>>(),
            settings.Options, typeof(TDbContext).FullName);
    }
}

/// <summary>Configures independent EF Core storage, development seed and configuration import options.</summary>
/// <example><code>ef.WithSeeds(seeds => seeds.Add("shipping-user", "demo")).WithConfigurationProvider();</code></example>
public sealed class EntityFrameworkSecretsBuilder(IConfiguration configuration = null)
    : ManagedSecretsBuilder<EntityFrameworkSecretsBuilder>(configuration)
{
    private readonly IConfigurationSection seedSection = configuration?.GetSection("Secrets:Seeds");
    internal readonly List<SecretRecord> Seeds = [];
    internal bool SeedsRequested;
    internal SecretsConfigurationProvider Source;
    internal readonly SecretsConfigurationBuilder Import = new();

    /// <summary>Protects the store master key with a named RSA certificate. Previous names can only unlock existing keys.</summary>
    /// <example><code>ef.WithEncryptionCertificate("current", "archive");</code></example>
    public EntityFrameworkSecretsBuilder WithEncryptionCertificate(string name, params string[] historicalNames)
    {
        this.Options.SelectCertificate(name, historicalNames);
        return this;
    }

    /// <summary>Captures the Secrets:Seeds entries once, independently of configuration reloads.</summary>
    /// <example><code>ef.WithSeeds();</code></example>
    public EntityFrameworkSecretsBuilder WithSeeds()
    {
        this.SeedsRequested = true;
        foreach (var section in this.seedSection?.GetChildren() ?? [])
        {
            this.Seeds.Add(ParseSeed(section));
        }

        return this;
    }

    /// <summary>Captures explicit development seeds, allowing the startup task to insert only missing names.</summary>
    /// <example><code>ef.WithSeeds(seeds => seeds.Add("shipping-id", "demo", isSecret: false));</code></example>
    public EntityFrameworkSecretsBuilder WithSeeds(Action<SecretsSeedBuilder> configure)
    {
        this.SeedsRequested = true;
        var seeds = new SecretsSeedBuilder();
        configure(seeds);
        this.Seeds.AddRange(seeds.Values);
        return this;
    }

    /// <summary>Imports current text values into the supplied configuration manager after database initialization.</summary>
    /// <example><code>ef.WithConfigurationProvider(p => p.WithPrefix("Shipping--"));</code></example>
    public EntityFrameworkSecretsBuilder WithConfigurationProvider(Action<SecretsConfigurationBuilder> configure = null)
    {
        this.Source ??= new SecretsConfigurationProvider();
        configure?.Invoke(this.Import);
        return this;
    }

    private static SecretRecord ParseSeed(IConfigurationSection section)
    {
        var key = section["Key"];
        var type = section["ContentType"];
        var isSecret = true;
        if (section["Value"] is not { } value || !SecretNames.IsValid(key) ||
            section["IsSecret"] is { } flag && !bool.TryParse(flag, out isSecret))
        {
            return null;
        }

        var binary = type?.ToLowerInvariant() is "application/x-pkcs12" or "application/octet-stream" ||
            string.Equals(section["Encoding"], "base64", StringComparison.OrdinalIgnoreCase);
        try
        {
            return new SecretRecord(new SecretInfo(key, IsSecret: isSecret, IsBinary: binary, ContentType: type),
                binary ? Convert.FromBase64String(value) : Encoding.UTF8.GetBytes(value));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>Collects development values for a single insert-only startup pass.</summary>
/// <example><code>seeds.Add("shipping-id", "demo").Add("shipping-pfx", bytes);</code></example>
public sealed class SecretsSeedBuilder
{
    internal readonly List<SecretRecord> Values = [];

    /// <summary>Adds text without trimming or converting an empty string to a missing value.</summary>
    /// <example><code>seeds.Add("shipping-user", "demo");</code></example>
    public SecretsSeedBuilder Add(string key, string value, bool isSecret = true, string contentType = null)
    {
        this.Values.Add(value is null ? null : new SecretRecord(
            new SecretInfo(key, IsSecret: isSecret, ContentType: contentType), Encoding.UTF8.GetBytes(value)));
        return this;
    }

    /// <summary>Copies an opaque binary seed with its media type.</summary>
    /// <example><code>seeds.Add("shipping-pfx", bytes, "application/x-pkcs12");</code></example>
    public SecretsSeedBuilder Add(string key, ReadOnlyMemory<byte> value, string contentType = "application/octet-stream", bool isSecret = true)
    {
        this.Values.Add(new SecretRecord(new SecretInfo(key, IsSecret: isSecret, IsBinary: true, ContentType: contentType), value));
        return this;
    }
}

/// <summary>Limits the optional configuration import and controls remote refreshes.</summary>
/// <example><code>provider.WithPrefix("Shipping--").ReloadEvery(TimeSpan.FromMinutes(5));</code></example>
public sealed class SecretsConfigurationBuilder
{
    internal string Prefix;
    internal TimeSpan? Interval;

    /// <summary>Restricts the indexed query without stripping the matching prefix.</summary>
    /// <example><code>provider.WithPrefix("Shipping--");</code></example>
    public SecretsConfigurationBuilder WithPrefix(string prefix)
    {
        this.Prefix = SecretNames.Normalize(prefix ?? string.Empty);
        return this;
    }

    /// <summary>Enables background configuration reloads at a positive interval.</summary>
    /// <example><code>provider.ReloadEvery(TimeSpan.FromMinutes(5));</code></example>
    public SecretsConfigurationBuilder ReloadEvery(TimeSpan interval)
    {
        this.Interval = interval;
        return this;
    }
}
