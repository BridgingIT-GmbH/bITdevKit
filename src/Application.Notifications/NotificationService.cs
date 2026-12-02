namespace BridgingIT.DevKit.Application.Notifications;

using System.Security.Cryptography;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Admits typed messages and reads their delivery state.</summary>
/// <example><code>await service.QueueAsync(message, new NotificationQueueOptions(), cancellationToken);</code></example>
public sealed class NotificationService<TMessage>(
    INotificationOutboxStore store, NotificationTypeRegistry registry, IServiceProvider services,
    ILogger<NotificationService<TMessage>> logger, NotificationAudit audit) : INotificationService<TMessage>
    where TMessage : class, INotificationMessage
{
    private static readonly JsonSerializerOptions JsonOptions = DefaultJsonSerializerOptions.Create();

    /// <inheritdoc />
    public async Task<Result<NotificationReceipt>> QueueAsync(
        TMessage message, NotificationQueueOptions options = null, CancellationToken cancellationToken = default)
    {
        var registration = registry.Get(typeof(TMessage));
        var id = message?.Id is { } suppliedId && suppliedId != Guid.Empty ? suppliedId : Guid.NewGuid();
        var correlationId = CorrelationIdGenerator.GetOrCreate(null);
        using var correlation = CorrelationId.BeginScope(correlationId);
        var row = new NotificationOutboxRecord { Id = id, TypeKey = registration?.Key, CorrelationId = correlationId };
        var result = await audit.AdmitAsync(row, () => this.AdmitAsync(row, registration, message, options, cancellationToken))
            .ConfigureAwait(false);
        if (result.IsSuccess && !row.IsReplay())
        {
            try
            {
                services.GetService<INotificationOutboxWakeup>()?.Wake();
            }
            catch (Exception exception)
            {
                logger.LogWarning("Could not signal the notification worker for {NotificationId} ({ErrorType})", id, exception.GetType().Name);
            }
        }

        return result;
    }

    private async Task<Result<NotificationReceipt>> AdmitAsync(NotificationOutboxRecord row, NotificationRegistration registration,
        TMessage message, NotificationQueueOptions options, CancellationToken cancellationToken)
    {
        if (message is null)
            return RejectInvalid(row, [new ValidationError("A notification is required.")]);
        if (registration is null)
            return RejectInvalid(row, [new ValidationError(registry.IsUnavailable(typeof(TMessage))
                ? "The notification transport configuration is invalid."
                : "The notification type is not registered.")]);
        if (options?.ExpiresAtUtc is { } deadline && options.NotBeforeUtc is { } scheduled && deadline <= scheduled)
            return RejectInvalid(row, [new ValidationError("The delivery deadline must follow the scheduled time.")]);

        try
        {
            var notBefore = options?.NotBeforeUtc?.ToUniversalTime();
            var expires = options?.ExpiresAtUtc?.ToUniversalTime();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
            var fingerprint = Fingerprint(bytes, notBefore, expires);
            var prior = await store.FindAsync(row.Id, cancellationToken).ConfigureAwait(false);
            if (prior is not null)
                return NotificationOutboxOperations.Duplicate(prior, registration.Key, fingerprint, row);

            row.PayloadVersion = registration.Version;
            row.DeliveryKey = FormattableString.Invariant($"{registration.Key}:{registration.Version}");
            row.Fingerprint = fingerprint;
            row.ExpiresAt = expires;
            row.NextAttemptAt = notBefore ?? DateTimeOffset.MinValue;
            row.State = NotificationDeliveryState.Pending;
            row.Revision = Guid.NewGuid();

            var snapshot = JsonSerializer.Deserialize<TMessage>(bytes, JsonOptions);
            if (registration.Prepare?.Invoke(services, snapshot) is { IsFailure: true } validation)
                return RejectInvalid(row, validation.Errors);

            var summary = registration.SafeSummary?.Invoke(snapshot);
            row.Summary = summary is { Length: > 256 } ? summary[..256] : summary;
            if (snapshot is EmailMessage) row.InternetMessageId = MimeKit.Utils.MimeUtils.GenerateMessageId();

            var parts = registration.ExtractBinaryParts?.Invoke(snapshot) ?? [];
            if (parts.Any(part => part is null))
                return RejectInvalid(row, [new ValidationError("Notification binary parts must contain data.")]);

            bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            return await store.AdmitAsync(row, new NotificationPayload(bytes, parts), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            return RejectInvalid(row, [new ValidationError("The notification payload could not be serialized.")]);
        }
        catch (Exception exception)
        {
            logger.LogError("Could not enqueue notification {NotificationId} ({ErrorType})", row.Id, exception.GetType().Name);
            return Result<NotificationReceipt>.Failure(new NotificationError("The notification could not be stored."));
        }
    }

    private static Result<NotificationReceipt> RejectInvalid(NotificationOutboxRecord row, IEnumerable<IResultError> errors)
    {
        row.MarkInvalidAdmission();
        return Result<NotificationReceipt>.Failure().WithErrors(errors);
    }

    private static string Fingerprint(byte[] bytes, DateTimeOffset? notBefore, DateTimeOffset? expires)
    {
        using var buffer = new MemoryStream();
        using var document = JsonDocument.Parse(bytes);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            JsonSerializer.Serialize(writer, notBefore?.ToUnixTimeMilliseconds());
            JsonSerializer.Serialize(writer, expires?.ToUnixTimeMilliseconds());
            WriteCanonical(writer, document.RootElement);
            writer.WriteEndArray();
        }

        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    /// <inheritdoc />
    public async Task<Result<NotificationStatus>> GetStatusAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        try
        {
            var row = await store.FindAsync(messageId, cancellationToken).ConfigureAwait(false);
            return row is not null && row.TypeKey == registry.Get(typeof(TMessage))?.Key
                ? Result<NotificationStatus>.Success(row.ToStatus())
                : Result<NotificationStatus>.Failure(new NotFoundError());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError("Could not read notification {NotificationId} ({ErrorType})", messageId, exception.GetType().Name);
            return Result<NotificationStatus>.Failure(new NotificationError("The notification state could not be read."));
        }
    }

    /// <inheritdoc />
    public Task<Result> CancelAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        new NotificationOutboxOperations(store).CancelAsync(messageId, registry.Get(typeof(TMessage))?.Key, cancellationToken);

    /// <inheritdoc />
    public Task<Result<NotificationReceipt>> QueueAsync(TMessage message, CancellationToken cancellationToken) =>
        this.QueueAsync(message, null, cancellationToken);
}

/// <summary>Wakes the periodic worker after a successful durable admission.</summary>
/// <example><code>wakeup.Wake();</code></example>
public interface INotificationOutboxWakeup
{
    /// <summary>Signals a sweep when immediate processing is enabled.</summary>
    /// <example><code>wakeup.Wake();</code></example>
    void Wake();
}
