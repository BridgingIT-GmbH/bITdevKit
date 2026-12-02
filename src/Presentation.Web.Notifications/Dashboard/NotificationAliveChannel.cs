namespace BridgingIT.DevKit.Presentation.Web.Notifications.Dashboard;

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using DefaultJsonSerializerOptions = BridgingIT.DevKit.Common.DefaultJsonSerializerOptions;

/// <summary>Defines an input for composing a test notification.</summary>
/// <example><code>var field = new NotificationAliveField("printer", "Printer", MaxLength: 80);</code></example>
/// <param name="Name">The key passed to the message factory.</param>
/// <param name="Label">The operator-facing label.</param>
/// <param name="DefaultValue">The initial value shown in the dialog.</param>
/// <param name="MaxLength">The maximum submitted length.</param>
/// <param name="Required">Whether the operator must supply a value.</param>
/// <param name="Kind">How the dashboard renders the input.</param>
public sealed record NotificationAliveField(string Name, string Label, string DefaultValue = null,
    int MaxLength = 256, bool Required = true, NotificationAliveFieldKind Kind = NotificationAliveFieldKind.Text);

/// <summary>Chooses the control for a test notification input.</summary>
/// <example><code>var kind = NotificationAliveFieldKind.Multiline;</code></example>
public enum NotificationAliveFieldKind
{
    /// <summary>A single line of text.</summary>
    Text,

    /// <summary>A single email address.</summary>
    Email,

    /// <summary>Multiple lines of text.</summary>
    Multiline
}

/// <summary>Connects a dashboard test form to the typed notification service registered by the host.</summary>
/// <example><code>var available = NotificationAliveChannel.GetAvailable(services);</code></example>
public sealed class NotificationAliveChannel
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private static readonly IReadOnlyList<NotificationAliveField> PayloadFields = Array.AsReadOnly<NotificationAliveField>(
        [new("payload", "Payload JSON", "{}", 16384, Kind: NotificationAliveFieldKind.Multiline)]);
    private static readonly NotificationAliveChannel Email = Create<EmailMessage>("Email",
        [
            new("recipient", "Recipient", MaxLength: 254, Kind: NotificationAliveFieldKind.Email),
            new("subject", "Subject", "DevKit alive notification"),
            new("message", "Message", "This is a test notification from the DevKit dashboard.", 4096,
                Kind: NotificationAliveFieldKind.Multiline)
        ],
        (id, fields) => Result<EmailMessage>.Success(EmailMessage.Create().Id(id).To(fields["recipient"])
            .Subject(fields["subject"]).TextBody(fields["message"]).Build()));
    private readonly Type messageType;
    private readonly Func<IServiceProvider, Guid, IReadOnlyDictionary<string, string>, CancellationToken, Task<Result<NotificationReceipt>>> queue;

    private NotificationAliveChannel(Type messageType, string label, IReadOnlyList<NotificationAliveField> fields,
        Func<IServiceProvider, Guid, IReadOnlyDictionary<string, string>, CancellationToken, Task<Result<NotificationReceipt>>> queue)
    {
        this.messageType = messageType;
        this.Label = label;
        this.Fields = fields;
        this.queue = queue;
    }

    /// <summary>The channel label shown to operators.</summary>
    /// <example><code>var label = channel.Label;</code></example>
    public string Label { get; }

    /// <summary>The inputs for composing a test notification.</summary>
    /// <example><code>var fields = channel.Fields;</code></example>
    public IReadOnlyList<NotificationAliveField> Fields { get; }

    /// <summary>Creates a test form that submits through the notification service for the specified message type.</summary>
    /// <example><code>var channel = NotificationAliveChannel.Create&lt;PrintMessage&gt;("Print", fields, createMessage);</code></example>
    public static NotificationAliveChannel Create<TMessage>(string label, IEnumerable<NotificationAliveField> fields,
        Func<Guid, IReadOnlyDictionary<string, string>, Result<TMessage>> createMessage)
        where TMessage : class, INotificationMessage
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(createMessage);
        var inputs = fields.ToArray();
        if (inputs.Any(field => field is null || string.IsNullOrWhiteSpace(field.Name) ||
            string.IsNullOrWhiteSpace(field.Label) || field.MaxLength <= 0 ||
            !field.Name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ||
            !Enum.IsDefined(field.Kind) || field.DefaultValue?.Length > field.MaxLength) ||
            inputs.Select(field => field.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Length)
        {
            throw new ArgumentException("Test notification inputs require unique names, labels, and valid lengths.", nameof(fields));
        }

        return new(typeof(TMessage), label, Array.AsReadOnly(inputs), async (services, id, values, ct) =>
        {
            var result = createMessage(id, values);
            if (result.IsFailure) return Result<NotificationReceipt>.Failure().WithErrors(result.Errors);
            if (result.Value?.Id != id)
                return Result<NotificationReceipt>.Failure(new ValidationError("The test message must use the supplied submission ID."));

            return await services.GetRequiredService<INotificationService<TMessage>>().QueueAsync(result.Value, ct);
        });
    }

    /// <summary>Provides a test form for each transport registered in the current host.</summary>
    /// <example><code>var channels = NotificationAliveChannel.GetAvailable(request.HttpContext.RequestServices);</code></example>
    public static IReadOnlyDictionary<string, NotificationAliveChannel> GetAvailable(IServiceProvider services)
    {
        var registry = services.GetService<NotificationTypeRegistry>();
        if (registry is null) return new Dictionary<string, NotificationAliveChannel>();

        var channels = new Dictionary<string, NotificationAliveChannel>(StringComparer.Ordinal);
        foreach (var channel in services.GetServices<NotificationAliveChannel>())
        {
            if (registry.Get(channel.messageType) is { } transport)
                channels[transport.Key] = channel;
        }

        if (registry.Get(typeof(EmailMessage)) is { } email)
            channels.TryAdd(email.Key, Email);

        foreach (var registration in registry.Registrations)
        {
            channels.TryAdd(registration.Key, new NotificationAliveChannel(registration.MessageType, registration.Key, PayloadFields,
                (sp, id, fields, ct) => QueuePayloadAsync(registration, sp, id, fields["payload"], ct)));
        }

        return channels.OrderBy(channel => channel.Value.Label, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>Queues a test notification using the submitted form values.</summary>
    /// <example><code>var receipt = await channel.QueueAsync(services, id, values, cancellationToken);</code></example>
    public Task<Result<NotificationReceipt>> QueueAsync(IServiceProvider services, Guid id,
        IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken) =>
        this.queue(services, id, values, cancellationToken);

    private static Task<Result<NotificationReceipt>> QueuePayloadAsync(NotificationRegistration registration, IServiceProvider services,
        Guid id, string json, CancellationToken cancellationToken)
    {
        INotificationMessage message;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject payload)
                return InvalidPayload("Enter a JSON object for the notification payload.");

            var contract = JsonOptions.GetTypeInfo(registration.MessageType);
            var identityName = contract.Properties.FirstOrDefault(property => property.PropertyType == typeof(Guid) &&
                property.AttributeProvider is PropertyInfo { Name: nameof(INotificationMessage.Id) })?.Name ?? "id";
            foreach (var key in payload.Select(field => field.Key).Where(key => key.Equals(identityName, StringComparison.OrdinalIgnoreCase)).ToArray())
                payload.Remove(key);
            payload[identityName] = JsonValue.Create(id);
            message = payload.Deserialize(contract) as INotificationMessage;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or ArgumentException)
        {
            return InvalidPayload("The JSON payload does not match the selected notification type.");
        }

        return message?.Id == id
            ? registration.Queue(services, message, cancellationToken)
            : InvalidPayload("This message type needs a custom test form that can assign the submission ID.");
    }

    private static Task<Result<NotificationReceipt>> InvalidPayload(string message) =>
        Task.FromResult(Result<NotificationReceipt>.Failure(new ValidationError(message)));

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = DefaultJsonSerializerOptions.Create();
        options.MakeReadOnly();
        return options;
    }
}
