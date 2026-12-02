namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Resolves notification payload versions and their single registered transport.</summary>
/// <example><code>registry.Add&lt;EmailMessage, SmtpNotificationTransport&gt;("email", 1);</code></example>
public sealed class NotificationTypeRegistry
{
    private readonly Dictionary<Type, NotificationRegistration> registrations = [];
    private readonly Dictionary<string, NotificationRegistration> keys = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, string> unavailable = [];

    /// <summary>Registers a payload type and its provider adapter.</summary>
    /// <example><code>registry.Add&lt;EmailMessage, SmtpNotificationTransport&gt;("email", 1);</code></example>
    public void Add<TMessage, TTransport>(string key, int version, NotificationTypeOptions<TMessage> options = null)
        where TMessage : class, INotificationMessage
        where TTransport : class, INotificationTransport<TMessage>
    {
        this.EnsureCanRegister(typeof(TMessage), key, version);
        if (options?.AttemptTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("The notification attempt timeout must be positive.", nameof(options));
        }

        if ((options?.ExtractBinaryParts is null) != (options?.RestoreBinaryParts is null))
        {
            throw new ArgumentException("Binary part extraction and restoration must be configured together.");
        }

        var token = key + ":" + version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (options?.ValidateConfiguration?.Invoke().IsFailure == true)
        {
            this.unavailable.Add(typeof(TMessage), key);
            return;
        }

        var prepare = options?.Prepare;
        var summary = options?.SafeSummary;
        var extract = options?.ExtractBinaryParts;
        var restore = options?.RestoreBinaryParts;
        var registration = new NotificationRegistration(key, version, typeof(TMessage),
            (services, message, context, ct) => services.GetRequiredService<TTransport>().SendAsync((TMessage)message, context, ct),
            prepare is null ? null : (services, message) => prepare(services, (TMessage)message),
            summary is null ? null : message => summary((TMessage)message), options?.DeduplicationScope, options?.AttemptTimeout,
            extract is null ? null : message => extract((TMessage)message),
            restore is null ? null : (message, parts) => restore((TMessage)message, parts))
        {
            Queue = (services, message, ct) => services.GetRequiredService<INotificationService<TMessage>>().QueueAsync((TMessage)message, ct),
            CheckHealth = typeof(IHealthCheck).IsAssignableFrom(typeof(TTransport))
                ? (services, context, ct) => ((IHealthCheck)services.GetRequiredService<TTransport>()).CheckHealthAsync(context, ct)
                : null
        };
        this.registrations.Add(typeof(TMessage), registration);
        this.keys.Add(token, registration);
    }

    /// <summary>Gets the registration for the admitted type.</summary>
    /// <example><code>var registration = registry.Get(typeof(EmailMessage));</code></example>
    public NotificationRegistration Get(Type type) => this.registrations.GetValueOrDefault(type);

    /// <summary>Gets the registration of a persisted payload.</summary>
    /// <example><code>var registration = registry.Get("email", 1);</code></example>
    public NotificationRegistration Get(string typeKey, int version) =>
        this.keys.GetValueOrDefault(typeKey + ":" + version.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Lists all readable type and version combinations.</summary>
    /// <example><code>var supported = registry.Supported;</code></example>
    public IReadOnlyCollection<string> Supported => this.keys.Keys;

    /// <summary>Lists all configured notification types and their adapters.</summary>
    /// <example><code>var registrations = registry.Registrations;</code></example>
    public IReadOnlyCollection<NotificationRegistration> Registrations => this.registrations.Values;

    internal IReadOnlyCollection<string> UnavailableKeys() => this.unavailable.Values;

    internal bool IsUnavailable(Type type) => this.unavailable.ContainsKey(type);

    internal void RegisterUnavailable(Type type, string key, int version)
    {
        this.EnsureCanRegister(type, key, version);
        this.unavailable.Add(type, key);
    }

    private void EnsureCanRegister(Type type, string key, int version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > 120 || !key.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character is '-' or '_') || version < 1)
            throw new ArgumentException("A notification key must use lowercase ASCII letters, digits, hyphens or underscores and its version must be positive.");

        if (this.registrations.ContainsKey(type) || this.unavailable.ContainsKey(type) ||
            this.keys.Values.Any(item => item.Key == key) || this.unavailable.ContainsValue(key))
            throw new InvalidOperationException("The notification type or delivery key is already registered.");
    }
}

/// <summary>Identifies a registered payload and the adapter to invoke after claiming it.</summary>
/// <example><code>var typeKey = registration.Key;</code></example>
/// <param name="Key">The persisted delivery key.</param>
/// <param name="Version">The payload version.</param>
/// <param name="MessageType">The CLR type to decode.</param>
/// <param name="Send">The attempt operation resolved in a worker scope.</param>
/// <param name="Prepare">The optional validation and default application, operating on a snapshot.</param>
/// <param name="SafeSummary">The optional projection for operator use.</param>
/// <param name="DeduplicationScope">The optional provider-side deduplication scope.</param>
/// <param name="AttemptTimeout">The optional transport-specific timeout.</param>
/// <param name="ExtractBinaryParts">Moves binary data out of the message snapshot.</param>
/// <param name="RestoreBinaryParts">Restores the original binary data into the claimed message.</param>
public sealed record NotificationRegistration(
    string Key, int Version, Type MessageType,
    Func<IServiceProvider, object, NotificationDeliveryContext, CancellationToken, Task<NotificationDeliveryOutcome>> Send,
    Func<IServiceProvider, object, Result> Prepare, Func<object, string> SafeSummary,
    Func<IServiceProvider, string> DeduplicationScope, TimeSpan? AttemptTimeout,
    Func<object, IReadOnlyList<byte[]>> ExtractBinaryParts, Action<object, IReadOnlyList<byte[]>> RestoreBinaryParts)
{
    /// <summary>Submits an instance of the registered message type through its normal admission service.</summary>
    /// <example><code>var receipt = await registration.Queue(services, message, cancellationToken);</code></example>
    public Func<IServiceProvider, object, CancellationToken, Task<Result<NotificationReceipt>>> Queue { get; init; }

    /// <summary>Runs the optional health check implemented by the registered transport.</summary>
    /// <example><code>var result = await registration.CheckHealth(services, context, cancellationToken);</code></example>
    public Func<IServiceProvider, HealthCheckContext, CancellationToken, Task<HealthCheckResult>> CheckHealth { get; init; }
}
