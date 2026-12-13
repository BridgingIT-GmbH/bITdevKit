namespace BridgingIT.DevKit.Application.Notifications;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    /// <example><code>var result = await service.QueueAsync(message, new NotificationQueueOptions(), cancellationToken);</code></example>
    public Task<Result<NotificationReceipt>> QueueAsync(
        TMessage message, NotificationQueueOptions options = null, CancellationToken cancellationToken = default) =>
        this.QueueCoreAsync<object>(message, null, options, null, cancellationToken);

    /// <summary>Queues a message with the concrete template request through the shared outbox admission flow.</summary>
    /// <typeparam name="TModel">The type of the model used to prepare the notification.</typeparam>
    /// <param name="message">The message envelope and any supplied fallback content.</param>
    /// <param name="request">The template request, including any fields specific to this message type.</param>
    /// <param name="options">The optional delivery window.</param>
    /// <param name="messageCulture">The optional fallback culture. If omitted for email, the email's culture is used.</param>
    /// <param name="cancellationToken">Cancels admission before the outbox commit.</param>
    /// <remarks>
    /// A new submission requires a content resolver for the message type.
    /// Same-ID replay compares the concrete request type, request data, and normalized culture inputs.
    /// </remarks>
    /// <example><code>var receipt = await service.QueueTemplatedAsync(message, request, cancellationToken: cancellationToken);</code></example>
    public Task<Result<NotificationReceipt>> QueueTemplatedAsync<TModel>(
        TMessage message, NotificationTemplateRequest<TModel> request, NotificationQueueOptions options = null,
        string messageCulture = null, CancellationToken cancellationToken = default) =>
        request is null
            ? Task.FromResult(Result<NotificationReceipt>.Failure(new ValidationError("A notification template request is required.")))
            : this.QueueCoreAsync(message, request, options, messageCulture, cancellationToken);

    private async Task<Result<NotificationReceipt>> QueueCoreAsync<TModel>(
        TMessage message, NotificationTemplateRequest<TModel> request, NotificationQueueOptions options,
        string messageCulture, CancellationToken cancellationToken)
    {
        var registration = registry.Get(typeof(TMessage));
        var id = message?.Id is { } suppliedId && suppliedId != Guid.Empty ? suppliedId : Guid.NewGuid();
        var correlationId = CorrelationIdGenerator.GetOrCreate(null);
        using var correlation = CorrelationId.BeginScope(correlationId);
        var row = new NotificationOutboxRecord { Id = id, TypeKey = registration?.Key, CorrelationId = correlationId };
        var result = await audit.AdmitAsync(row, () => this.AdmitAsync(row, registration, message, request, options, messageCulture, cancellationToken))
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

    private async Task<Result<NotificationReceipt>> AdmitAsync<TModel>(NotificationOutboxRecord row, NotificationRegistration registration,
        TMessage message, NotificationTemplateRequest<TModel> request, NotificationQueueOptions options,
        string messageCulture, CancellationToken cancellationToken)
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
            var fingerprintInput = bytes;
            TMessage snapshot = null;
            string culture = null;
            if (request is not null)
            {
                var requestType = request.GetType();
                var modelType = request.Model?.GetType();
                JsonElement serializedRequest;
                try
                {
                    serializedRequest = JsonSerializer.SerializeToElement(request, requestType, JsonOptions);
                    request = (NotificationTemplateRequest<TModel>)serializedRequest.Deserialize(requestType, JsonOptions);
                }
                catch (NotSupportedException)
                {
                    return RejectInvalid(row, [new ValidationError("The notification template request could not be serialized with its declared contract.")]);
                }

                if (request is null || string.IsNullOrWhiteSpace(request.TemplateName) || request.Model is null)
                    return RejectInvalid(row, [new ValidationError("A notification template name and model are required.")]);
                if (request.Model.GetType() != modelType)
                    return RejectInvalid(row, [new ValidationError("The notification template model must retain its runtime type during serialization.")]);

                snapshot = JsonSerializer.Deserialize<TMessage>(bytes, JsonOptions);
                var email = snapshot as EmailMessage;
                var requestedCulture = request.CultureOverride ?? messageCulture ?? email?.Culture;
                culture = NormalizeCulture(requestedCulture);
                if (requestedCulture is not null && culture is null)
                    return RejectInvalid(row, [new ValidationError("The notification template culture is invalid.")]);

                if (request.CultureOverride is not null)
                    request = request with { CultureOverride = culture };

                if (email is not null && NormalizeCulture(email.Culture) is { } emailCulture && emailCulture != email.Culture)
                {
                    email.Culture = emailCulture;
                    bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
                }

                fingerprintInput = SerializeTemplatedFingerprintInput(bytes, requestType, serializedRequest, request.CultureOverride, culture);
            }

            var submissionHash = Fingerprint(fingerprintInput, notBefore, expires);
            var prior = await store.FindAsync(row.Id, cancellationToken).ConfigureAwait(false);
            if (prior is not null)
                return await this.CheckReplayAsync(prior, row, submissionHash, cancellationToken).ConfigureAwait(false);

            row.PayloadVersion = registration.Version;
            row.DeliveryKey = FormattableString.Invariant($"{registration.Key}:{registration.Version}");
            row.Fingerprint = Convert.ToHexString(submissionHash);
            row.ExpiresAt = expires;
            row.NextAttemptAt = notBefore ?? DateTimeOffset.MinValue;
            row.State = NotificationDeliveryState.Pending;
            row.Revision = Guid.NewGuid();

            snapshot ??= JsonSerializer.Deserialize<TMessage>(bytes, JsonOptions);
            if (services.GetService<INotificationContentStrategyResolver<TMessage>>() is { } resolver)
            {
                var submittedId = snapshot.Id;
                var selection = resolver.Resolve(snapshot, request);
                if (selection.IsFailure)
                    return RejectInvalid(row, selection.Errors).WithMessages(selection.Messages);
                if (selection.Value is not { } strategy)
                    return RejectInvalid(row, [new ValidationError("The notification content resolver did not select a strategy.")]);

                var prepared = await strategy.PrepareAsync(snapshot, request, culture, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (prepared.IsFailure)
                    return RejectInvalid(row, prepared.Errors).WithMessages(prepared.Messages);
                if (prepared.Value is null || prepared.Value.Id != submittedId)
                    return RejectInvalid(row, [new ValidationError("Prepared notification content must preserve the message identifier.")]);
                snapshot = prepared.Value;
            }
            else if (request is not null)
            {
                return RejectInvalid(row, [new ValidationError("A notification content resolver is required for template requests.")]);
            }

            if (registration.Prepare?.Invoke(services, snapshot) is { IsFailure: true } validation)
                return RejectInvalid(row, validation.Errors);

            var summary = registration.SafeSummary?.Invoke(snapshot);
            row.Summary = summary is { Length: > 256 } ? summary[..256] : summary;
            if (snapshot is EmailMessage) row.InternetMessageId = MimeKit.Utils.MimeUtils.GenerateMessageId();

            var parts = registration.ExtractBinaryParts?.Invoke(snapshot) ?? [];
            if (parts.Any(part => part is null))
                return RejectInvalid(row, [new ValidationError("Notification binary parts must contain data.")]);

            bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            var payload = new NotificationPayload(bytes, parts);
            if (services.GetService<NotificationOutboxPolicy>()?.EncryptContent == true)
            {
                var key = await NotificationContentProtection.ResolveKeyAsync(services, null, cancellationToken).ConfigureAwait(false);
                row.Fingerprint = NotificationContentProtection.Fingerprint(row, key, submissionHash);
                payload = NotificationContentProtection.Protect(row, key, payload);
            }

            var result = await store.AdmitAsync(row, payload, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure && result.Errors.OfType<ConflictError>().Any())
            {
                // A concurrent writer may have used a different key or protection setting.
                var winner = await store.FindAsync(row.Id, cancellationToken).ConfigureAwait(false);
                if (winner is not null)
                {
                    row.ClearAdmissionRejectionReason();
                    return await this.CheckReplayAsync(winner, row, submissionHash, cancellationToken).ConfigureAwait(false);
                }
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NotificationContentProtection.NotificationEncryptionKeyUnavailableException)
        {
            logger.LogWarning("A notification encryption key is unavailable for {NotificationId}", row.Id);
            return Result<NotificationReceipt>.Failure(new NotificationError("The notification encryption key is unavailable."));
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

    private async Task<Result<NotificationReceipt>> CheckReplayAsync(
        NotificationOutboxRecord stored, NotificationOutboxRecord submission, byte[] submissionHash, CancellationToken cancellationToken)
    {
        if (stored.TypeKey != submission.TypeKey || !NotificationContentProtection.IsProtected(stored))
            return NotificationOutboxOperations.Duplicate(stored, submission.TypeKey, Convert.ToHexString(submissionHash), submission);

        var payload = await store.LoadPayloadAsync(stored.Id, cancellationToken).ConfigureAwait(false);
        var keyId = NotificationContentProtection.ReadKeyId(payload);
        var key = await NotificationContentProtection.ResolveKeyAsync(services, keyId, cancellationToken).ConfigureAwait(false);
        return NotificationOutboxOperations.Duplicate(stored, submission.TypeKey,
            NotificationContentProtection.Fingerprint(stored, key, submissionHash), submission);
    }

    private static Result<NotificationReceipt> RejectInvalid(NotificationOutboxRecord row, IEnumerable<IResultError> errors)
    {
        row.MarkInvalidAdmission();
        return Result<NotificationReceipt>.Failure().WithErrors(errors);
    }

    private static string NormalizeCulture(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        try
        {
            return CultureInfo.GetCultureInfo(name).Name;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static byte[] SerializeTemplatedFingerprintInput(
        byte[] message, Type requestType, JsonElement request, string cultureOverride, string culture)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "template-v1");
            writer.WritePropertyName("message");
            writer.WriteRawValue(message);
            writer.WriteString("culture", culture);
            writer.WritePropertyName("requestType");
            WriteRequestType(writer, requestType);
            writer.WritePropertyName("request");
            writer.WriteStartObject();
            foreach (var property in request.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "model":
                        // Keep the serializer's exact model bytes through canonical JSON hashing.
                        writer.WriteBase64String(property.Name, Encoding.UTF8.GetBytes(property.Value.GetRawText()));
                        break;
                    case "cultureOverride":
                        writer.WriteString(property.Name, cultureOverride);
                        break;
                    default:
                        property.WriteTo(writer);
                        break;
                }
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteRequestType(Utf8JsonWriter writer, Type type)
    {
        // Keep replay stable across assembly version changes, including for generic arguments.
        writer.WriteStartArray();
        if (type.IsArray)
        {
            writer.WriteStringValue(type.IsSZArray ? "vector" : "array");
            writer.WriteNumberValue(type.GetArrayRank());
            WriteRequestType(writer, type.GetElementType());
        }
        else
        {
            var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
            writer.WriteStringValue(definition.Assembly.GetName().Name);
            writer.WriteStringValue(definition.FullName);
            foreach (var argument in type.GenericTypeArguments)
                WriteRequestType(writer, argument);
        }

        writer.WriteEndArray();
    }

    private static byte[] Fingerprint(byte[] bytes, DateTimeOffset? notBefore, DateTimeOffset? expires)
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

        return SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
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
