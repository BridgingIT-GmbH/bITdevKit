// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Collects host-wide defaults and named registrations prior to host startup.</summary>
/// <example><code>services.AddCertificates(c => c.WithHealthChecks().Add("listener", b => b.FromStore("example.org")));</code></example>
public sealed class CertificatesBuilder
{
    private readonly Dictionary<string, List<Action<CertificateBuilder>>> contributions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IConfiguration> configurations = [];
    private bool health;
    private TimeSpan? warning;
    private TimeSpan? critical;
    private TimeSpan? timeout;
    private TimeSpan? retry;
    private TimeSpan? maximumRetry;
    private TimeSpan? debounce;
    private TimeSpan? poll;
    internal bool metrics;

    internal CertificatesBuilder(IServiceCollection services) => this.Services = services;

    /// <summary>Gets the host collection for optional integrations.</summary>
    /// <example><code>var services = certificates.Services;</code></example>
    public IServiceCollection Services { get; }

    /// <summary>Declares a source or additional requirements for one logical name.</summary>
    /// <example><code>certificates.Add("client", b => b.FromFile(path).ForClientAuthentication());</code></example>
    public CertificatesBuilder Add(string name, Action<CertificateBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        if (!this.contributions.TryGetValue(name, out var actions))
        {
            this.contributions.Add(name, actions = []);
        }

        actions.Add(configure);
        return this;
    }

    /// <summary>Enables the certificate series if the host provides DevKit Metrics.</summary>
    /// <example><code>certificates.WithMetrics();</code></example>
    public CertificatesBuilder WithMetrics(bool enabled = true)
    {
        this.metrics = enabled;
        return this;
    }

    /// <summary>Adds the aggregate ready check exactly once.</summary>
    /// <example><code>certificates.WithHealthChecks();</code></example>
    public CertificatesBuilder WithHealthChecks()
    {
        if (!this.health)
        {
            this.health = true;
            this.Services.AddLogging().AddHealthChecks().AddCheck<CertificatesHealthCheck>("Certificates", tags: ["ready", "certificates"]);
        }

        return this;
    }

    /// <summary>Sets the default expiration warning window.</summary>
    /// <example><code>certificates.WarnBeforeExpiration(TimeSpan.FromDays(45));</code></example>
    public CertificatesBuilder WarnBeforeExpiration(TimeSpan duration)
    {
        this.warning = duration;
        return this;
    }

    /// <summary>Sets the default degraded readiness window.</summary>
    /// <example><code>certificates.CriticalBeforeExpiration(TimeSpan.FromDays(10));</code></example>
    public CertificatesBuilder CriticalBeforeExpiration(TimeSpan duration)
    {
        this.critical = duration;
        return this;
    }

    /// <summary>Sets the budget for a complete load and validation.</summary>
    /// <example><code>certificates.WithLoadTimeout(TimeSpan.FromSeconds(15));</code></example>
    public CertificatesBuilder WithLoadTimeout(TimeSpan duration)
    {
        this.timeout = duration;
        return this;
    }

    /// <summary>Sets the lower and upper bounds of exponential retry delay.</summary>
    /// <example><code>certificates.WithRetryDelay(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(3));</code></example>
    public CertificatesBuilder WithRetryDelay(TimeSpan initial, TimeSpan maximum)
    {
        this.retry = initial;
        this.maximumRetry = maximum;
        return this;
    }

    /// <summary>Sets the quiet period after the last file event.</summary>
    /// <example><code>certificates.WithFileDebounce(TimeSpan.FromSeconds(2));</code></example>
    public CertificatesBuilder WithFileDebounce(TimeSpan duration)
    {
        this.debounce = duration;
        return this;
    }

    /// <summary>Sets the fallback interval for pollable sources.</summary>
    /// <example><code>certificates.ReloadEvery(TimeSpan.FromMinutes(30));</code></example>
    public CertificatesBuilder ReloadEvery(TimeSpan interval)
    {
        this.poll = interval;
        return this;
    }

    internal void AddConfiguration(IConfiguration configuration)
    {
        if (!this.configurations.Contains(configuration))
        {
            this.configurations.Add(configuration);
        }
    }

    internal IEnumerable<CertificateBuilder> Freeze(IServiceProvider services)
    {
        var settings = this.configurations.Select(config => config is IConfigurationSection { Key: "Certificates" } section
            ? section : config.GetSection("Certificates")).ToArray();
        var definitions = new Dictionary<string, CertificateBuilder>(StringComparer.OrdinalIgnoreCase);
        var config = this.configurations.FirstOrDefault() ?? services.GetService<IConfiguration>();
        CertificateBuilder Find(string name)
        {
            if (!definitions.TryGetValue(name, out var builder))
            {
                definitions.Add(name, builder = new CertificateBuilder(name, config)
                {
                    warning = this.warning ?? ReadInterval("WarnBeforeExpiration", TimeSpan.FromDays(30)),
                    critical = this.critical ?? ReadInterval("CriticalBeforeExpiration", TimeSpan.FromDays(7)),
                    timeout = this.timeout ?? ReadInterval("LoadTimeout", TimeSpan.FromSeconds(30)),
                    retry = this.retry ?? ReadInterval("InitialRetryDelay", TimeSpan.FromSeconds(5)),
                    maximumRetry = this.maximumRetry ?? ReadInterval("MaximumRetryDelay", TimeSpan.FromMinutes(5)),
                    debounce = this.debounce ?? ReadInterval("FileDebounce", TimeSpan.FromSeconds(1)),
                    interval = this.poll ?? ReadInterval("ReloadInterval", TimeSpan.FromMinutes(15))
                });
            }

            return builder;
        }

        TimeSpan ReadInterval(string key, TimeSpan fallback) =>
            TimeSpan.TryParse(settings.LastOrDefault(x => x[key] != null)?[key], out var value) ? value : fallback;

        foreach (var section in settings)
        {
            var registrations = section.GetSection("Registrations");
            foreach (var item in (registrations.Exists() ? registrations : section).GetChildren().Where(x => x.GetChildren().Any()))
            {
                var definition = Find(item.Key);
                definition.Configure(item);
            }
        }

        foreach (var (name, actions) in this.contributions)
        {
            var builder = Find(name);
            foreach (var configure in actions)
            {
                try { configure(builder); }
                catch (Exception) { builder.error = "InvalidCertificateConfiguration"; }
            }
        }

        var requirements = services.GetServices<CertificateRequirement>()
            .Concat(services.GetServices<CertificateRequirementSource>().SelectMany(source => source()));
        foreach (var requirement in requirements.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
        {
            Find(requirement.Name).UsedBy(requirement.Consumer).ForPurpose(requirement.Purpose);
        }

        foreach (var definition in definitions.Values)
        {
            var registration = definition.Snapshot();
            if (registration.consumers.Contains("Secrets:Encryption"))
            {
                registration.RequirePrivateKey().RequireKeyUsage(X509KeyUsageFlags.KeyEncipherment).Validate(certificate =>
                {
                    using var rsa = certificate.GetRSAPublicKey();
                    return rsa is { KeySize: >= 2048 } ? Result.Success() : Result.Failure(CertificateSources.Error("SecretEncryption"));
                });
                if (registration.source.Kind == "Secrets" || registration.password.Secret != null)
                {
                    registration.error = "CircularDependency";
                }
                else if (registration.source.Kind == "AzureKeyVault")
                {
                    registration.error = "InvalidCertificateConfiguration";
                }
            }

            yield return registration;
        }
    }
}
