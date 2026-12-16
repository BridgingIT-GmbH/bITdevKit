namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

/// <summary>Registers a shared notification worker and its message transports.</summary>
/// <example><code>services.AddNotifications(configuration, notifications => notifications.AddEmail());</code></example>
public static class NotificationRegistrationExtensions
{
    /// <summary>Registers the outbox, using in-memory storage unless the host selects another store.</summary>
    /// <param name="services">The host service collection.</param>
    /// <param name="configuration">The host configuration that supplies notification settings.</param>
    /// <param name="configure">The transports and other registrations to apply when notifications are enabled.</param>
    /// <example><code>services.AddNotifications(configuration, notifications => notifications.WithOutbox&lt;CustomStore&gt;().AddEmail());</code></example>
    public static IServiceCollection AddNotifications(
        this IServiceCollection services, IConfiguration configuration, Action<NotificationsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(descriptor => descriptor.ServiceType == typeof(NotificationFeatureOptions)))
        {
            throw new InvalidOperationException("The shared notification outbox is already configured.");
        }

        var builder = new NotificationsBuilder(services, configuration);
        configure(builder);
        if (!builder.IsEnabled)
        {
            return services.AddSingleton(new NotificationFeatureOptions(false));
        }

        var stores = services.Where(descriptor => descriptor.ServiceType == typeof(INotificationOutboxStore)).ToArray();
        var configuredStores = stores.Count(descriptor => descriptor.ImplementationType != typeof(InMemoryNotificationOutboxStore));
        var hasUsableTransport = builder.Registry.Supported.Count > 0;
        var hasInvalidConfiguration = builder.Registry.UnavailableKeys().Count > 0;
        if (configuredStores > 1 || (!hasUsableTransport && !hasInvalidConfiguration))
        {
            throw new InvalidOperationException("Notifications require one outbox store and at least one transport.");
        }

        var policy = builder.Policy;
        if (policy.BatchSize <= 0 || policy.MaxAttempts <= 0 || policy.WakeCapacity <= 0 ||
            policy.Interval <= TimeSpan.Zero || policy.AttemptTimeout <= TimeSpan.Zero ||
            policy.LeaseDuration < TimeSpan.FromMilliseconds(3) || policy.RetryDelay <= TimeSpan.Zero ||
            policy.ArchiveAfter <= TimeSpan.Zero || policy.PurgeAfter <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Notification sizes, limits and durations must be positive.");
        }

        if (policy.StartupDelay < TimeSpan.Zero || policy.StartupDelay.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(policy.StartupDelay), "The notification startup delay must be a nonnegative timer duration.");

        if (configuredStores == 0)
        {
            builder.WithInMemoryOutbox();
        }
        else
        {
            foreach (var fallback in stores.Where(descriptor => descriptor.ImplementationType == typeof(InMemoryNotificationOutboxStore)))
                services.Remove(fallback);
        }

        if (builder.GetEncryptionConfiguration().KeyProvider is { } keyProvider)
            services.AddKeyedSingleton<IEncryptionKeyProvider>(builder.GetEncryptionProviderKey(), keyProvider);
        services.AddSingleton(new NotificationFeatureOptions(true));
        services.AddSingleton(builder.Registry);
        services.AddSingleton(policy);
        services.AddSingleton(builder.AuditSelection);
        var audit = AuditBoundaryRegistrationCatalog.GetOrAdd(services, "Notifications", "Admission", "Delivery");
        audit.Select("Admission", builder.AuditSelection.Admission ? "selected" : "omitted");
        audit.Select("Delivery", builder.AuditSelection.Delivery ? "selected" : "omitted");
        services.AddSingleton<NotificationAudit>();
        services.AddScoped<NotificationOutboxOperations>();
        services.AddScoped<NotificationOutboxQueries>();
        services.AddHealthChecks()
            .AddCheck<NotificationsHealthCheck>("Notifications", tags: ["ready", "notifications"], timeout: TimeSpan.FromSeconds(15));
        if (hasInvalidConfiguration || services.Any(service => service.ServiceType == typeof(SmtpAuthenticationState)))
        {
            services.AddLogging();
            services.AddHostedService<NotificationConfigurationWarnings>();
        }

        if (hasUsableTransport && !EnvironmentExtensions.IsBuildTimeOpenApiGeneration())
        {
            services.AddBackgroundWorker<NotificationOutboxService, INotificationOutboxWakeup>();
        }

        return services;
    }
}

/// <summary>Configures one store and the adapters that use it.</summary>
/// <example><code>notifications.AddTransport&lt;PrintMessage, PrintTransport&gt;("print");</code></example>
public sealed class NotificationsBuilder
{
    private readonly IConfiguration configuration;
    private readonly int initialServiceCount;
    private NotificationOutboxPolicy policy;
    private EncryptionKeyConfiguration encryption;
    private bool fluentEncryption;

    /// <summary>Creates a builder that applies configuration before fluent overrides.</summary>
    /// <example><code>var builder = new NotificationsBuilder(services, configuration);</code></example>
    public NotificationsBuilder(IServiceCollection services, IConfiguration configuration = null)
    {
        this.Services = services;
        this.configuration = configuration;
        this.initialServiceCount = services.Count;
        this.IsEnabled = configuration?.GetValue("Notifications:Enabled", true) ?? true;
    }

    /// <summary>The application's service collection.</summary>
    /// <example><code>builder.Services.AddScoped&lt;PrintTransport&gt;();</code></example>
    public IServiceCollection Services { get; }

    /// <summary>The shared retry, scheduling and retention policy.</summary>
    /// <example><code>builder.Policy.Immediate = true;</code></example>
    public NotificationOutboxPolicy Policy => this.policy ??= this.ReadPolicy();

    internal EncryptionKeyConfiguration GetEncryptionConfiguration() =>
        this.encryption ??= EncryptionKeyConfiguration.Read(this.configuration?.GetSection("Notifications:Encryption"));

    internal string GetEncryptionProviderKey() => this.fluentEncryption
        ? NotificationContentProtection.FluentKeyProvider
        : NotificationContentProtection.ConfiguredKeyProvider;

    /// <summary>Configures notification writes and active and historical keys for this outbox.</summary>
    /// <example><code>notifications.WithEncryption(true, "current", keys).AddEmail();</code></example>
    public NotificationsBuilder WithEncryption(bool enabled, string activeKeyId, IReadOnlyDictionary<string, byte[]> keys)
    {
        if (!this.IsEnabled) return this;

        this.encryption = EncryptionKeyConfiguration.Create(enabled, activeKeyId, keys);
        this.fluentEncryption = true;
        this.Policy.EncryptContent = enabled;
        return this;
    }

    private NotificationOutboxPolicy ReadPolicy()
    {
        var policy = this.configuration?.GetSection("Notifications:Outbox").Get<NotificationOutboxPolicy>() ?? new();
        policy.EncryptContent = this.GetEncryptionConfiguration().Enabled ?? policy.EncryptContent;
        return policy;
    }

    /// <summary>Indicates whether this builder registers notification services.</summary>
    /// <example><code>var enabled = builder.IsEnabled;</code></example>
    public bool IsEnabled { get; private set; }

    /// <summary>Overrides the host's Notifications:Enabled setting before registering the feature.</summary>
    /// <example><code>notifications.Enabled().AddEmail();</code></example>
    public NotificationsBuilder Enabled(bool value = true)
    {
        if (value != this.IsEnabled && this.Services.Count != this.initialServiceCount)
            throw new InvalidOperationException("Set Enabled before configuring notification services.");

        this.IsEnabled = value;
        return this;
    }

    /// <summary>The payload type and transport registrations.</summary>
    /// <example><code>var types = builder.Registry.Supported;</code></example>
    public NotificationTypeRegistry Registry { get; } = new();

    /// <summary>The selected notification audit boundaries.</summary>
    /// <example><code>var enabled = builder.AuditSelection.Admission;</code></example>
    public NotificationAuditSelection AuditSelection { get; private set; } = new();

    /// <summary>Chooses which notification boundaries use registered DevKit Auditing.</summary>
    /// <example><code>builder.WithAuditing(admission: true, delivery: false);</code></example>
    public NotificationsBuilder WithAuditing(bool admission = true, bool delivery = true)
    {
        this.AuditSelection = new(admission, delivery);
        return this;
    }

    /// <summary>Registers a store for all notification types and applies overrides to the shared outbox policy.</summary>
    /// <example><code>builder.WithOutbox&lt;CustomStore&gt;(options => options.Immediate = true);</code></example>
    public NotificationsBuilder WithOutbox<TStore>(Action<NotificationOutboxPolicy> configure = null)
        where TStore : class, INotificationOutboxStore
    {
        if (!this.IsEnabled) return this;
        configure?.Invoke(this.Policy);
        this.Services.AddScoped<INotificationOutboxStore, TStore>();
        return this;
    }

    /// <summary>Configures the shared outbox policy and registers process-local storage as the default.</summary>
    /// <example><code>notifications.WithInMemoryOutbox(options => options.Immediate = true);</code></example>
    public NotificationsBuilder WithInMemoryOutbox(Action<NotificationOutboxPolicy> configure = null)
    {
        if (!this.IsEnabled) return this;
        configure?.Invoke(this.Policy);
        this.Services.TryAddSingleton<INotificationOutboxStore, InMemoryNotificationOutboxStore>();
        return this;
    }

    /// <summary>Registers a payload contract and its sole transport adapter.</summary>
    /// <example><code>builder.AddTransport&lt;PrintMessage, PrintTransport&gt;("print");</code></example>
    public NotificationsBuilder AddTransport<TMessage, TTransport>(
        string key, int version = 1, Action<NotificationTypeOptions<TMessage>> configure = null)
        where TMessage : class, INotificationMessage
        where TTransport : class, INotificationTransport<TMessage>
    {
        if (!this.IsEnabled) return this;
        var options = new NotificationTypeOptions<TMessage>();
        configure?.Invoke(options);
        this.Registry.Add<TMessage, TTransport>(key, version, options);
        if (!this.Registry.IsUnavailable(typeof(TMessage)))
        {
            this.Services.AddScoped<TTransport>();
            if (options.ContentResolverType is { } resolverType)
                this.Services.AddScoped(typeof(INotificationContentStrategyResolver<TMessage>), resolverType);
        }

        this.RegisterNotificationService<TMessage>();
        return this;
    }

    /// <summary>Registers SMTP email and configures optional template content preparation for that message type.</summary>
    /// <example><code>builder.AddEmail(email => email.WithTemplating&lt;ReservationEmailStrategy&gt;());</code></example>
    public NotificationsBuilder AddEmail(Action<SmtpNotificationBuilder> configure = null)
    {
        if (!this.IsEnabled) return this;
        SmtpSettings settings;
        try
        {
            settings = this.configuration?.GetSection("Notifications:Email:Smtp").Get<SmtpSettings>() ?? new SmtpSettings();
        }
        catch (InvalidOperationException)
        {
            return this.MarkEmailConfigurationInvalid();
        }

        var email = new SmtpNotificationBuilder(settings);
        configure?.Invoke(email);
        settings.UseOAuth2 |= settings.AccessTokenName is not null;
        try
        {
            email.Validate(this.Services);
        }
        catch (InvalidOperationException)
        {
            return this.MarkEmailConfigurationInvalid();
        }

        if (settings.AccessTokenName is not null)
        {
            this.Services.TryAddScoped<INotificationSmtpTokenProvider, ManagedSmtpTokenProvider>();
        }

        if (settings.ClientCertificateName is not null)
        {
            this.Services.AddSingleton(new CertificateRequirement(
                settings.ClientCertificateName, "Notifications:Email", CertificatePurpose.ClientAuthentication));
        }

        if (settings.PasswordSecretName is not null)
        {
            this.Services.AddSingleton(new SecretConsumer(settings.PasswordSecretName, "Notifications", "SMTP"));
        }

        this.Services.AddSingleton(settings);
        this.Services.AddSingleton(services => new SmtpAuthenticationState(settings, services,
            this.Services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(INotificationSmtpTokenProvider) &&
                !descriptor.IsKeyedService)?.ImplementationType == typeof(ManagedSmtpTokenProvider)));
        this.Services.AddScoped<Func<ISmtpClient>>(services =>
            () => email.CreateClient(services));
        var result = this.AddTransport<EmailMessage, SmtpNotificationTransport>("email", configure: options =>
        {
            options.Prepare = (services, message) => services.GetRequiredService<SmtpAuthenticationState>().ConfigurationError is { } error
                ? Result.Failure(new ValidationError(error))
                : SmtpNotificationTransport.Prepare(message, services.GetRequiredService<SmtpSettings>());
            options.AttemptTimeout = settings.AttemptTimeout;
            options.ExtractBinaryParts = ExtractEmailParts;
            options.RestoreBinaryParts = RestoreEmailParts;
        });
        email.RegisterContentServices(this.Services);
        this.Services.AddScoped<ITemplatedEmailService, TemplatedEmailService>();
        return result;
    }

    private NotificationsBuilder MarkEmailConfigurationInvalid()
    {
        this.Registry.RegisterUnavailable(typeof(EmailMessage), "email", 1);
        this.RegisterNotificationService<EmailMessage>();
        this.Services.AddScoped<ITemplatedEmailService, TemplatedEmailService>();
        return this;
    }

    private void RegisterNotificationService<TMessage>() where TMessage : class, INotificationMessage
    {
        this.Services.AddScoped<NotificationService<TMessage>>();
        this.Services.AddScoped<INotificationService<TMessage>>(services => services.GetRequiredService<NotificationService<TMessage>>());
    }

    private static IReadOnlyList<byte[]> ExtractEmailParts(EmailMessage email)
    {
        var parts = new List<byte[]>();
        foreach (var part in (email.Attachments ?? []).Concat(email.InlineResources ?? []))
        {
            parts.Add(part.Content);
            part.Content = null;
        }

        return parts;
    }

    private static void RestoreEmailParts(EmailMessage email, IReadOnlyList<byte[]> content)
    {
        var parts = (email.Attachments ?? []).Concat(email.InlineResources ?? []).ToArray();
        if (parts.Length != content.Count || parts.Any(part => part is null))
            throw new InvalidDataException("Email resources do not match the stored payload.");
        for (var index = 0; index < parts.Length; index++) parts[index].Content = content[index];
    }
}

/// <summary>Configures SMTP delivery and optional content preparation for email.</summary>
/// <example><code>email.WithSmtpSettings(settings => settings.Sender("Service Desk", "desk@example.com"));</code></example>
public sealed class SmtpNotificationBuilder(SmtpSettings settings)
{
    private Func<IServiceProvider, ISmtpClient> createClient;
    private bool fake;
    private bool templating;
    private Type templateStrategyType;
    private Type contentResolverType = typeof(EmailContentStrategyResolver);

    /// <summary>Enables the default email template strategy when the host has registered one.</summary>
    /// <example><code>email.WithTemplating();</code></example>
    public SmtpNotificationBuilder WithTemplating()
    {
        this.templating = true;
        this.templateStrategyType = null;
        return this;
    }

    /// <summary>Enables a specific scoped template strategy for email.</summary>
    /// <example><code>email.WithTemplating&lt;ReservationEmailStrategy&gt;();</code></example>
    public SmtpNotificationBuilder WithTemplating<TStrategy>()
        where TStrategy : class, IEmailTemplateContentStrategy
    {
        this.templating = true;
        this.templateStrategyType = typeof(TStrategy);
        return this;
    }

    /// <summary>Selects a scoped resolver for email content preparation.</summary>
    /// <example><code>email.WithTemplating().WithContentResolver&lt;CustomEmailResolver&gt;();</code></example>
    public SmtpNotificationBuilder WithContentResolver<TResolver>()
        where TResolver : class, INotificationContentStrategyResolver<EmailMessage>
    {
        this.contentResolverType = typeof(TResolver);
        return this;
    }

    /// <summary>Registers the selected email content services after SMTP setup succeeds.</summary>
    /// <example><code>email.RegisterContentServices(services);</code></example>
    public void RegisterContentServices(IServiceCollection services)
    {
        services.AddScoped<DefaultEmailContentStrategy>();
        services.AddScoped(typeof(INotificationContentStrategyResolver<EmailMessage>), this.contentResolverType);
        if (!this.templating)
            return;

        var strategyType = this.templateStrategyType;
        if (strategyType is not null)
            services.TryAdd(ServiceDescriptor.Scoped(strategyType, strategyType));

        services.AddScoped(provider =>
        {
            var renderer = strategyType is null
                ? provider.GetService<IEmailTemplateContentStrategy>()
                : (IEmailTemplateContentStrategy)provider.GetRequiredService(strategyType);
            return renderer is null ? null : new TemplatedEmailContentStrategy(renderer);
        });
        services.AddScoped<Func<TemplatedEmailContentStrategy>>(provider => provider.GetService<TemplatedEmailContentStrategy>);
    }

    /// <summary>Overrides bound connection and sender settings.</summary>
    /// <example><code>email.WithSmtpSettings(settings => settings.Host = "smtp.example.com");</code></example>
    public SmtpNotificationBuilder WithSmtpSettings(Action<SmtpSettings> configure)
    {
        configure(settings);
        return this;
    }

    /// <summary>Authenticates each session with OAuth2 for the configured username.</summary>
    /// <example><code>email.WithAccessToken("mail-delivery");</code></example>
    public SmtpNotificationBuilder WithAccessToken(string name)
    {
        settings.AccessTokenName = name ?? string.Empty;
        settings.UseOAuth2 = true;
        return this;
    }

    /// <summary>Requires the current named client certificate for every SMTP connection.</summary>
    /// <example><code>email.WithClientCertificate("relay-client");</code></example>
    public SmtpNotificationBuilder WithClientCertificate(string name)
    {
        settings.ClientCertificateName = name ?? string.Empty;
        return this;
    }

    /// <summary>Reads the current password from Secrets when opening a session.</summary>
    /// <example><code>email.WithPasswordFromSecret("relay-password");</code></example>
    public SmtpNotificationBuilder WithPasswordFromSecret(string name)
    {
        settings.PasswordSecretName = name ?? string.Empty;
        settings.Password = null;
        return this;
    }

    /// <summary>Requires a TLS connection and an authenticated relay when enabled.</summary>
    /// <example><code>email.RequireAuthentication();</code></example>
    public SmtpNotificationBuilder RequireAuthentication(bool enabled = true)
    {
        settings.RequireAuthentication = enabled;
        return this;
    }

    /// <summary>Uses a new MailKit SMTP client per delivery attempt.</summary>
    /// <example><code>email.WithSmtpClient();</code></example>
    public SmtpNotificationBuilder WithSmtpClient()
    {
        this.createClient = null;
        this.fake = false;
        return this;
    }

    /// <summary>Uses a supplied factory for each independent SMTP connection.</summary>
    /// <example><code>email.WithSmtpClient(_ => new SmtpClient());</code></example>
    public SmtpNotificationBuilder WithSmtpClient(Func<IServiceProvider, ISmtpClient> factory)
    {
        this.createClient = factory ?? throw new ArgumentNullException(nameof(factory));
        this.fake = false;
        return this;
    }

    /// <summary>Logs delivery locally using the DevKit fake SMTP client.</summary>
    /// <example><code>email.WithFakeSmtpClient();</code></example>
    public SmtpNotificationBuilder WithFakeSmtpClient()
    {
        this.createClient = services => new FakeSmtpClient(services.GetRequiredService<ILogger<FakeSmtpClient>>());
        if (string.IsNullOrWhiteSpace(settings.Host)) settings.Host = "localhost";
        this.fake = true;
        return this;
    }

    /// <summary>Uses the fake SMTP client when the bound SMTP settings have no host.</summary>
    /// <param name="defaultSenderAddress">The fake sender address to use when no sender address is configured.</param>
    /// <param name="defaultSenderName">The display name paired with the fake sender address.</param>
    /// <example><code>email.WithFakeSmtpClientFallback("desk@example.com", "Service Desk");</code></example>
    public SmtpNotificationBuilder WithFakeSmtpClientFallback(string defaultSenderAddress = null, string defaultSenderName = null)
    {
        if (!string.IsNullOrWhiteSpace(settings.Host)) return this;

        if (defaultSenderAddress is not null && string.IsNullOrWhiteSpace(settings.SenderAddress))
            settings.Sender(defaultSenderName, defaultSenderAddress);

        return this.WithFakeSmtpClient();
    }

    /// <summary>Creates an isolated SMTP session for one attempt.</summary>
    /// <example><code>using var client = email.CreateClient(services);</code></example>
    public ISmtpClient CreateClient(IServiceProvider services) => this.createClient is not null
        ? this.createClient(services)
        : settings.ClientCertificateName is null ? new SmtpClient() : new CertificateSmtpClient();

    /// <summary>Validates SMTP settings and optional token provider registration.</summary>
    /// <example><code>email.Validate(services);</code></example>
    public void Validate(IServiceCollection services)
    {
        if (string.IsNullOrWhiteSpace(settings.Host) || settings.Port is <= 0 or > 65535 ||
            !Enum.IsDefined(settings.ConnectionMode) ||
            (settings.AttemptTimeout is { } timeout && (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)) ||
            settings.SenderAddress is not null && !MimeKit.MailboxAddress.TryParse(settings.SenderAddress, out _) ||
            settings.EnvelopeSender is not null && !MimeKit.MailboxAddress.TryParse(settings.EnvelopeSender, out _) ||
            settings.UseOAuth2 && (string.IsNullOrWhiteSpace(settings.Username) ||
                settings.AccessTokenName is null && !services.Any(descriptor => descriptor.ServiceType == typeof(INotificationSmtpTokenProvider))) ||
            settings.AccessTokenName is not null && string.IsNullOrWhiteSpace(settings.AccessTokenName) ||
            settings.ClientCertificateName is not null && string.IsNullOrWhiteSpace(settings.ClientCertificateName) ||
            settings.PasswordSecretName is not null && (string.IsNullOrWhiteSpace(settings.PasswordSecretName) ||
                string.IsNullOrWhiteSpace(settings.Username) || settings.UseOAuth2 || settings.Password is not null) ||
            !this.fake && !settings.UseOAuth2 && !string.IsNullOrEmpty(settings.Username) &&
                settings.PasswordSecretName is null && settings.Password is null)
        {
            throw new InvalidOperationException("The SMTP connection, authentication or sender configuration is invalid.");
        }
    }
}
