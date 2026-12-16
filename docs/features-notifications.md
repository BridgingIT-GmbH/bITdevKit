<img class="bdk-doc-icon" src="assets/features/notifications.svg" width="32" height="32" alt="" align="right">

# Notifications

> Queue typed notifications durably, deliver them through channel-specific transports, and inspect their outcomes through a shared outbox.

[TOC]

## Overview

Notifications delivers application messages such as reservation confirmations, SMS alerts, and print jobs. Application code queues a typed message and receives an outbox receipt. A hosted worker then hands the message to its registered transport.

DevKit supplies an SMTP adapter and a fake SMTP client. You can register additional message types and transports against the same outbox.

## Challenges

- A process can stop after a request accepts a notification but before the provider receives it.
- A provider may accept a message just before the connection drops. Sending it again can create a duplicate.
- Separate queues for each channel duplicate scheduling, retry, and operational code.
- Operators need to investigate delivery problems without reading recipients, message bodies, or attachments.

## Solution

`INotificationService<TMessage>` validates and commits each notification before returning a receipt. The worker claims eligible messages using renewable leases, then calls the transport registered for each message type. It records confirmed handoffs, schedules retryable failures, and holds outcomes that require review. The dashboard and operator API read outbox metadata through the same query service.

## Key Features

- Queue receipts and typed status lookup through `Result<T>`.
- One shared store and worker for all registered message types.
- Optional encryption at rest for messages and attachments.
- Scheduled delivery, deadlines, cancellation, and repeat submission with a stable ID.
- SMTP with separate text and HTML bodies, attachments, inline resources, and partial recipient outcomes.
- Periodic polling and an optional post-commit wake-up through the same hosted worker.
- An authenticated dashboard, a separate operator API, and configurable retention.

## Architecture

```mermaid
sequenceDiagram
	actor App as Calling application
	participant API as INotificationService
	participant Store as Shared outbox
	participant Worker as NotificationOutboxService
	participant Transport as Registered transport
	participant Provider as Delivery provider

	App->>API: QueueAsync(message, options)
	API->>Store: Commit metadata and content
	Store-->>API: Durable receipt
	opt Immediate mode
		API->>Worker: Signal a sweep
	end
	API-->>App: Result with receipt
	Worker->>Store: Select due rows and claim one
	Worker->>Store: Load claimed content and record attempt start
	Worker->>Transport: SendAsync(message, context)
	Transport->>Provider: Attempt one handoff
	Provider-->>Transport: Provider response
	Transport-->>Worker: Delivery outcome
	Worker->>Store: Record outcome with the active lease token
```

| Component | Responsibility |
| --- | --- |
| `INotificationService<TMessage>` | Queue, look up, and cancel notifications of one registered type. |
| `NotificationTypeRegistry` | Map a persisted type key and payload version to a message model and transport. |
| `INotificationOutboxStore` | Commit metadata and content together, select eligible work, and apply conditional state changes. |
| `NotificationOutboxService` | Reuse `BackgroundWorkerService` for delivery, lease recovery, and retention. |
| `INotificationTransport<TMessage>` | Map a typed message to a provider request and classify one delivery attempt. |
| `NotificationOutboxQueries` and `NotificationOutboxOperations` | Provide metadata reads and operator actions for the presentation layer. |

## Use Cases

- Queue a reservation confirmation after the booking commits.
- Schedule an appointment reminder with a deadline so late delivery loses its eligibility.
- Send print jobs and email through separate transports while keeping one operational history.
- Use [Jobs](features-jobs.md) to generate recurring notifications. Use [Queueing](features-queueing.md) for general background work and [Messaging](features-messaging.md) to publish events to independent subscribers.

Keep recipient preferences and the decision to send in application code. Supply the email content directly or queue a [template request](#queue-an-email-with-templating) with the configured renderer.

## Basic Usage

Queue a reservation email through fake SMTP and the default in-memory outbox. Reference `BridgingIT.DevKit.Application.Notifications`.

Choose the setup that fits your host.

- **Local or test worker.** Follow the quickstart below for in-memory storage and fake SMTP.
- **Durable worker.** [Register the EF Core outbox](#entity-framework-core) and [configure a relay](#configure-smtp).
- **Custom channels.** [Register a message type and transport](#register-another-transport) alongside email or on its own.
- **Dashboard.** [Enable and authorize the host dashboard](#use-the-dashboard). It discovers enabled Notifications automatically.
- **Operator API.** [Opt into API routes](#enable-the-operator-api) with a host authorization policy.
- **Audited delivery.** [Enable auditing](#enable-auditing) for admission, delivery, or both.
- **Disable Notifications.** [Turn the feature off](#disable-notifications) for a host or environment.

### Configure the outbox

```csharp
builder.Services.AddNotifications(builder.Configuration, notifications => notifications
	.WithInMemoryOutbox(options => options.Immediate = true)
	.AddEmail(email => email
		.WithFakeSmtpClient()
		.WithSmtpSettings(settings => settings.Sender("Reservations", "desk@example.com"))));
```

### Queue and track a message

Inject `INotificationService<EmailMessage>` into application code. Once the host starts, use the service to queue the message and keep the returned ID. Use `Map` when the caller only needs that ID and should receive the original errors on failure.

```csharp
static async Task<Result<Guid>> QueueConfirmationAsync(
	INotificationService<EmailMessage> notifications, CancellationToken cancellationToken)
{
	var email = EmailMessage.Create()
		.To("guest@example.com")
		.Subject("Reservation confirmed")
		.TextBody("Your reservation is ready.")
		.HtmlBody("<p>Your reservation is ready.</p>")
		.Build();

	var result = await notifications.QueueAsync(email, cancellationToken);
	return result.Map(receipt => receipt.MessageId);
}
```

A successful receipt contains the message ID and `QueuedAtUtc`. After the worker runs, the fake SMTP client logs that it accepted a message and includes the recipient count. Read the resulting state with `GetStatusAsync`. The value is available when the result succeeds.

```csharp
var status = await notifications.GetStatusAsync(messageId, cancellationToken);
if (status.IsSuccess)
{
	Console.WriteLine(status.Value.State); // Accepted once fake SMTP runs.
}
```

## Compose email

`EmailMessage.Create()` returns an `EmailMessageBuilder`. Call `Build()` to create the message with its own recipient, header, and attachment collections. You can also initialize `EmailMessage` directly. Admission applies the same validation and sender defaults to both forms.

| Builder methods | Behavior |
| --- | --- |
| `To`, `Cc`, `Bcc` | Append recipients on each call. Supply at least one valid recipient across the three lists. |
| `From`, `ReplyTo` | Set the visible sender and optional reply address. The configured sender is used when you omit `From`. |
| `Subject`, `Priority` | Set the subject and MIME importance. |
| `TextBody`, `HtmlBody` | Supply one or both bodies. When you supply both, MimeKit creates multipart alternatives using your plain-text content. |
| `Header` | Set an allowed custom header. The adapter accepts `X-*`, `List-Unsubscribe`, and `List-Unsubscribe-Post`. |
| `AddAttachment` | Add a downloadable file with its name, bytes, and media type. |
| `AddInlineResource` | Add a resource for the HTML body. Use unique content IDs and reference them with `cid:` URLs. |
| `Id` | Supply a stable notification ID for repeat submission. The service generates the receipt ID when you omit it. |

```csharp
var email = EmailMessage.Create()
	.Id(confirmationId)
	.To("guest@example.com")
	.ReplyTo("help@example.com", "Reservations")
	.Subject("Your reservation details")
	.TextBody("Your confirmation is attached.")
	.HtmlBody("<p>Your confirmation is attached.</p><img src=\"cid:logo@example.com\" alt=\"Reservations\">")
	.AddAttachment("confirmation.pdf", confirmationPdf, "application/pdf")
	.AddInlineResource("logo@example.com", "logo.png", logoBytes, "image/png")
	.Build();
```

The outbox assigns an Internet `Message-ID` at admission and reuses it on each delivery attempt. When the SMTP relay accepts only some recipients, the outbox records `PartiallyAccepted` with the accepted and rejected counts. The worker holds the message for review. SMTP acceptance describes the handoff to the relay. Final mailbox delivery depends on the relay and recipient system.

### Queue an email with supplied content

Register email with `AddEmail()` and [configure SMTP](#configure-smtp). The built-in supplied-content strategy uses the subject and bodies on the message.

```csharp
services.AddNotifications(configuration, notifications => notifications
    .AddEmail());
```

Inject `INotificationService<EmailMessage>` as `notifications` and queue the message.

```csharp
var email = EmailMessage.Create()
    .To("guest@example.com")
    .Subject("Reservation R-1042 confirmed")
    .TextBody("Your reservation is confirmed for 12 December.")
    .Build();

var receipt = await notifications.QueueAsync(email, cancellationToken);
```

### Queue an email with templating

Use `WithTemplating()` when a rendering integration has registered a default `IEmailTemplateContentStrategy` with the host. The application supplies the template name and model for each email. The default strategy renders the subject, plain-text body, and HTML when requested. Notifications preserves the email's recipients and attachments.

```csharp
services.AddNotifications(configuration, notifications => notifications
    .AddEmail(email => email.WithTemplating()));
```

The email resolver chooses supplied content when no default strategy is registered. Ordinary SMTP validation applies in that case. Once the resolver selects a renderer, a missing template or rendering failure fails the submission. DevKit's template engine integration is planned. [Templating design](specs/spec-application-templating.md)

Inject `ITemplatedEmailService` as `notifications` and queue the same `EmailMessage` type with a template request. Supply a subject and body if the submission should also work on hosts without an enabled renderer.

```csharp
var email = EmailMessage.Create()
    .Id(confirmationId)
    .To("guest@example.com")
    .Subject("Your reservation is confirmed")
    .TextBody("Your reservation is ready.")
    .Build();
email.Culture = "en-GB";

var request = new EmailTemplateRequest<ReservationConfirmation>(
    "reservation-confirmation",
    new ReservationConfirmation("R-1042", new DateOnly(2026, 12, 12)),
    IncludeHtml: true);

var receipt = await notifications.QueueAsync(email, request, cancellationToken);

public sealed record ReservationConfirmation(string Reference, DateOnly Arrival);
```

`CultureOverride` on the request takes precedence over `EmailMessage.Culture`. If both are omitted, the strategy can use its default. When an enabled strategy returns incomplete content or a rendering error, queueing fails.

Use a concrete model type or configure JSON polymorphism on the declared base type. Queueing fails if the model's runtime type changes during serialization.

A matching request with the same ID returns the original receipt before rendering. Notifications stores the prepared email, and delivery retries reuse that content. For a different output type, see [Queue a print notification with a PDF strategy](#queue-a-print-notification-with-a-pdf-strategy).

## Configure SMTP

Replace `WithFakeSmtpClient()` with `WithSmtpClient()`, or use `AddEmail()` to select the default MailKit client. A custom factory passed to `WithSmtpClient(...)` must provide a fresh client for each attempt.

`AddNotifications(configuration, ...)` supplies the host configuration. `AddEmail()` binds SMTP settings from `Notifications:Email:Smtp`. Use `WithSmtpSettings` to override bound values.

Use `AddEmail(email => email.WithFakeSmtpClientFallback())` to select fake SMTP when the configured host is blank. You can supply a default sender address and display name for the fallback. The builder uses them only when it selects fake SMTP and the settings have no sender address.

When `AddEmail()` cannot bind or validate the SMTP settings, it disables the email transport and logs a warning at startup. Other registered transports continue to work. Email submissions fail validation, and the worker skips delivery for stored emails. Correct the settings and restart the host to enable email.

A valid SMTP configuration can omit the default sender when each message supplies its own `From` address.

```json
{
	"Notifications": {
		"Email": {
			"Smtp": {
				"Host": "smtp.example.com",
				"Port": 587,
				"ConnectionMode": "StartTls",
				"SenderAddress": "desk@example.com",
				"SenderName": "Reservations",
				"EnvelopeSender": "bounces@example.com",
				"AttemptTimeout": "00:00:15"
			}
		}
	}
}
```

| Setting | Behavior |
| --- | --- |
| `Host`, `Port` | Relay host and port. The port defaults to `587`. Set it to the value your relay requires. |
| `ConnectionMode` | `StartTls` requires a TLS upgrade and is the default. `ImplicitTls` uses TLS from connection start. Select `Plaintext` only for a trusted relay that requires it. |
| `SenderAddress`, `SenderName` | Visible sender defaults for messages that omit `From`. |
| `EnvelopeSender` | Optional SMTP bounce address. The visible sender stays the same. |
| `Username`, `Password` | Password authentication with settings bound at startup. Supply the password through protected configuration. Omitting credentials allows an anonymous relay by default. |
| `PasswordSecretName` | Resolve a text password from Secrets for each session. Requires a username. Omit `Password` and OAuth2 settings. |
| `UseOAuth2` | Use the configured username and the host's `INotificationSmtpTokenProvider`. Register a custom provider before `AddNotifications` or select a named access token. |
| `AccessTokenName` | Enable OAuth2 and select a named application token for the relay. Requires a username. |
| `ClientCertificateName` | Present a named client certificate over TLS, alone or with password or OAuth2 authentication. |
| `RequireAuthentication` | Require an authenticated TLS session and reject blank passwords for this relay. |
| `AttemptTimeout` | Optional timeout override for email. |

### Migrate to managed SMTP credentials

Keep the relay and sender settings above. Choose one `AddNotifications` registration for the host. For password authentication, register [Secrets](./common-secrets.md) and store the password under `smtp-password`. Omit the fixed password. The registration lists SMTP as a consumer of that key under Notifications.

```csharp
builder.Services.AddNotifications(builder.Configuration, notifications => notifications
	.AddEmail(email => email
		.WithSmtpSettings(settings => settings.Username = "desk@example.com")
		.WithPasswordFromSecret("smtp-password")
		.RequireAuthentication()));
```

For OAuth2, register an [access token](./common-utilities-access-tokens.md) with the audience and scopes the relay accepts. This example uses a separate `smtp-token` for mail delivery. Supply `Mail:ClientSecret` through protected host configuration.

The relay in this example also requires mutual TLS. Register [`shipping-client` for client authentication](./common-utilities-certificates.md) first. If your relay requires only OAuth2, omit `WithClientCertificate` and the certificate registration.

```csharp
builder.Services.AddAccessTokens(tokens => tokens
	.Add("smtp-token", token => token
		.WithTokenEndpoint("https://identity.example.com/token")
		.WithClientId("mail-service")
		.WithClientSecretFromConfiguration("Mail:ClientSecret", allowEmpty: false)
		.WithScopes("mail.send")
		.RequireHttps()));

builder.Services.AddNotifications(builder.Configuration, notifications => notifications
	.AddEmail(email => email
		.WithSmtpSettings(settings => settings.Username = "desk@example.com")
		.WithAccessToken("smtp-token")
		.WithClientCertificate("shipping-client")
		.RequireAuthentication()));
```

`WithAccessToken` enables OAuth2. Remove an existing `INotificationSmtpTokenProvider` registration to use the built-in `ManagedSmtpTokenProvider`. A previously registered provider takes precedence. To keep your own provider, set `UseOAuth2` and omit the token name.

Each session holds a certificate lease until the attempt finishes. A new connection picks up a replacement certificate. A [certificate-bound token](./common-utilities-access-tokens.md#bind-a-token-to-a-certificate) must match the name and generation of the certificate for that session.

For a relay with `RequireAuthentication()`, select `StartTls` or `ImplicitTls`. The built-in OAuth2 adapter rejects HTTP issuers and issuers with server validation disabled. A disabled token or failed credential lookup stops delivery. SMTP never switches to anonymous delivery after an authentication failure.

## Admission and delivery state

### Schedule a delivery window

Pass `NotificationQueueOptions` to set the earliest attempt or the delivery deadline. Supply a deadline later than the start when you set both. APIs use UTC `DateTimeOffset` values. The stores use UTC epoch milliseconds for comparison and indexing.

```csharp
var result = await notifications.QueueAsync(
	email,
	new NotificationQueueOptions(NotBeforeUtc: reminderTime, ExpiresAtUtc: appointmentTime),
	cancellationToken);
```

A delayed message stays `Pending` before it is eligible. A worker checks the deadline before starting each attempt. An attempt that has started may finish after the deadline.

### Reuse an ID and handle results

Use the same supplied ID, message input, and delivery window when repeating a submission. While the row is retained, a matching submission returns the original receipt. Changing the type, content, or delivery window for the same ID returns `ConflictError`. Keep the ID in application state when you need to repeat a submission after an interrupted request.

| Call | Success | Common failure |
| --- | --- | --- |
| `QueueAsync` | `Result<NotificationReceipt>` with the ID and UTC commit timestamp. | `ValidationError` for invalid input, `ConflictError` for a reused ID with different input, or `NotificationError` when storage fails. |
| `GetStatusAsync` | `Result<NotificationStatus>` with state, attempt count, timestamps, and safe diagnostics. | `NotFoundError` when the ID is missing or belongs to another type. |
| `CancelAsync` | `Result` after stopping pending delivery or confirming a prior cancellation. If the worker scheduled an automatic retry after an uncertain attempt, the notification stays `Unknown` for operator review. | `NotFoundError` for an ID outside the typed service and `ConflictError` when the row cannot be canceled, such as when a worker has claimed it. |

The outbox commit is independent of the caller's business transaction. If a notification depends on a successful booking, queue it after the booking commits or use a [Domain Event Outbox](features-domain-events.md) to bridge the business commit to later processing.

### Read the current state

| State | Meaning |
| --- | --- |
| `Pending` | Waiting for the first attempt or a scheduled retry. |
| `Leased` | A worker holds the current claim. |
| `Accepted` | The provider confirmed acceptance. |
| `PartiallyAccepted` | The provider confirmed acceptance for a subset of recipients. |
| `Failed` | The provider or adapter declined delivery permanently, or retryable failures used up the attempt budget. |
| `Unknown` | The worker could not establish the provider outcome and the notification requires review. |
| `Canceled` | The caller canceled the pending notification. |
| `Expired` | The delivery deadline passed before an eligible attempt could start. |
| `Resolved` | An operator recorded a decision on an unresolved notification. |

Archiving adds a timestamp while preserving the delivery state. A typed status lookup can still read the row until purge removes it.

### Trace deferred delivery

`QueueAsync` captures the current DevKit correlation ID. If an HTTP request supplies a valid `CorrelationId` header, request correlation middleware makes it available to `QueueAsync`. Outside HTTP, you can establish it with `CorrelationId.BeginScope(...)`. Admission generates an ID when the caller has none. [Request correlation](features-presentation-correlationid.md#ambient-correlation-scope)

The outbox stores the ID with the notification. Every attempt runs with that ID in `CorrelationId.Current` and in its application log scope, including retries and, with a durable store, delivery after a restart. Duplicate submissions keep the original ID. This works independently of Auditing. SMTP uses the separate Internet `Message-ID` for the email itself.

## Outbox storage

Register at least one transport per host. All registered message types share the same outbox.

### Encrypt message content

Generate a key with OpenSSL. This command generates 32 random bytes and prints them as Base64.

```bash
openssl rand -base64 32
```

Choose a key ID such as `2026-12` and save the command output in your host's secret configuration. For example, use the environment variable `Notifications__Encryption__Keys__2026-12`. Set `Notifications:Encryption:Enabled` to `true` and set `ActiveKeyId` to the chosen ID. The value in the example is a placeholder for the secret.

```json
{
  "Notifications": {
    "Encryption": {
      "Enabled": true,
      "ActiveKeyId": "2026-12",
      "Keys": {
        "2026-12": "<Base64-encoded key>"
      }
    }
  }
}
```

Register Notifications with `AddNotifications(builder.Configuration, ...)` to load these settings. A host-registered `IEncryptionKeyProvider` takes precedence when resolving keys. Upgrade all hosts that share an outbox before enabling encryption. Use the same encryption setting and key set on all hosts that write to it. `Notifications:Encryption:Enabled` defaults to `false` and takes precedence over `Notifications:Outbox:EncryptContent` when both are set.

For code-only setup, pass the write switch, active ID, and a dictionary of raw 32-byte keys to the fluent overload. It uses this key set ahead of appsettings and a host-wide provider. Keep historical keys in the dictionary when you change the active ID.

```csharp
notifications.WithEncryption(true, "2026-12", keys);
```

Encryption works with both the in-memory and EF Core outboxes. It covers every registered type. Notifications encrypts the serialized message, including addresses, bodies, headers, and filenames, and all binary parts. IDs, state, timestamps, counts, and safe summaries remain queryable. Keep personal data out of `SafeSummary` and other operational metadata.

Use a separate key set for Notifications. Start with one key. To rotate it, generate a fresh secret with the same command, add it under a new ID in `Keys`, set `ActiveKeyId` to the new ID, and restart the host. New notifications use the active key. Existing notifications use the key ID saved with the message. Keep historical keys available on every worker and admission host for as long as their rows may be delivered or replayed, including after a backup restore. Matching submissions use the key referenced by the stored notification to verify the original input. Changing the encryption setting affects new admissions. Existing plaintext stays readable until purged, and existing encrypted content still requires its original key.

If the active key is unavailable, new encrypted admissions fail. If a historical key is unavailable or its lookup times out during delivery, the worker records `encryption-key-unavailable` and tries again after `RetryDelay` without using a transport attempt. The lookup budget is the shorter of the transport attempt timeout and half the lease duration. If ciphertext fails authentication, the worker records `encrypted-content-invalid` and holds the notification for review. A prior uncertain provider outcome stays uncertain. [Blob Storage key setup](features-storage-blobs.md#compression-and-encryption-behaviors)

### In-memory outbox

`AddNotifications` uses an in-memory outbox by default. The worker and application scopes share the same store within a host. Each new host starts with an empty outbox. Use the default for tests and local development, or call `WithInMemoryOutbox()` to make the default explicit in the registration.

### Entity Framework Core

Configure `WithEntityFrameworkOutbox<TContext>()` to replace the in-memory outbox. For the SQLite example, reference `BridgingIT.DevKit.Infrastructure.EntityFramework` and `Microsoft.EntityFrameworkCore.Sqlite`.

Give the host context a set for the annotated outbox entity.

```csharp
public class ReservationsDbContext(DbContextOptions<ReservationsDbContext> options)
	: DbContext(options), INotificationOutboxContext
{
	public DbSet<NotificationOutboxEntity> NotificationOutbox { get; set; }
}
```

Register the context and select the EF Core outbox before building the host. Initialize the schema before starting the host. For a fresh, disposable SQLite database, you can call `Database.EnsureCreatedAsync()` from a scope on the built host.

This registration uses the configured SMTP relay and waits 10 seconds after application startup before the first sweep. [SMTP configuration](#configure-smtp)

```csharp
builder.Services.AddDbContext<ReservationsDbContext>(options =>
	options.UseSqlite("Data Source=reservations-notifications.db"));

builder.Services.AddNotifications(builder.Configuration, notifications => notifications
	.WithEntityFrameworkOutbox<ReservationsDbContext>(options =>
	{
		options.Immediate = true;
		options.StartupDelay = TimeSpan.FromSeconds(10);
	})
	.AddEmail());
```

`WithEntityFrameworkOutbox<TContext>()` uses the SQL Server, PostgreSQL, or SQLite provider configured on the host context. The store uses database UTC time for claims. This lets several workers share the same relational outbox while comparing lease deadlines against the same database clock.

The annotated `NotificationOutboxEntity` maps to the `__Notifications_Outbox` table. Its embedded `NotificationOutboxContent` maps to `Payload` and `BinaryParts` columns on the same row. History and maintenance reads project metadata. The delivery worker reads content by ID after claiming a row.

## Register another transport

To post to a Microsoft Teams channel, supply a custom transport and a gateway that calls a Teams Workflows webhook. The gateway maps a channel key to a webhook URL from the host's secret configuration and translates the provider response into a `NotificationDeliveryOutcome`. Use `NotificationDeliveryContext.MessageId` to correlate attempts for the same notification. [Set up a Teams Workflows webhook](https://support.microsoft.com/en-us/workflows/send-messages-in-teams-using-incoming-webhooks)

```csharp
public sealed record TeamsChannelMessage(Guid Id, string ChannelKey, string Text)
	: INotificationMessage;

public interface ITeamsChannelGateway
{
	Task<NotificationDeliveryOutcome> PostAsync(
		Guid notificationId, string channelKey, string text, CancellationToken cancellationToken);
}

public sealed class TeamsChannelTransport(ITeamsChannelGateway gateway) : INotificationTransport<TeamsChannelMessage>
{
	public Task<NotificationDeliveryOutcome> SendAsync(
		TeamsChannelMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken) =>
		gateway.PostAsync(context.MessageId, message.ChannelKey, message.Text, cancellationToken);
}
```

Register your `ITeamsChannelGateway` implementation with the host. Add the transport in the `AddNotifications` callback.

```csharp
notifications.AddTransport<TeamsChannelMessage, TeamsChannelTransport>("teams-channel", version: 1, configure: options =>
{
	options.SafeSummary = _ => "Teams channel post";
	options.AttemptTimeout = TimeSpan.FromSeconds(15);
});
```

Inject `INotificationService<TeamsChannelMessage>` as `notifications` and queue the channel post.

```csharp
var message = new TeamsChannelMessage(
    notificationId, "reservations", "Reservation R-1042 is ready for check-in.");
var receipt = await notifications.QueueAsync(message, cancellationToken);
```

For the built-in email transport, set `Notifications:Email:Smtp:AttemptTimeout` to `"00:00:15"` in appsettings for the same per-attempt limit. Each transport uses the shared `Notifications:Outbox:AttemptTimeout` when its own timeout is unset. [SMTP appsettings example](#configure-smtp)

| Type option | When to use it |
| --- | --- |
| `Prepare` | Apply defaults and validate the detached message before admission. Return a failure result to reject the message. |
| `SafeSummary` | Expose a short operator-safe label. Use a label such as a job category and keep document names and personal data out of it. |
| `AttemptTimeout` | Override the worker's shared attempt timeout for this adapter. |
| `ValidateConfiguration` | Return a failed `Result` to disable this transport at startup. Other transports stay available. |
| `DeduplicationScope` | Identify a provider that guarantees deduplication by message ID within that scope. This enables scoped automatic retries of uncertain outcomes. |
| `ExtractBinaryParts`, `RestoreBinaryParts` | Move binary data out of the serialized message and reconstruct it in the same order before delivery. Register both delegates together. |

Use `Accepted` for a confirmed provider handoff, `Retryable` for a temporary rejection, `PermanentFailure` when repeating the attempt cannot help, and `Unknown` when the provider may have accepted the message. Use `PartiallyAccepted` when only a subset was accepted. Report safe failure categories such as `printer-offline`.

Keep the type key stable across deployments. A worker that lacks the stored type and payload version skips delivery of that notification. Keep a worker that can read outstanding payloads available during a version change.

Use `ValidateConfiguration` to report expected configuration failures. Notifications logs a warning, reports the type as `InvalidConfiguration` in transport health, and rejects new submissions for that type. Errors such as duplicate keys or exceptions in registration still fail startup.

## Worker configuration and guarantees

`AddNotifications` binds worker settings from `Notifications:Outbox`. Pass an options callback to the outbox registration to override those settings in code.

When the host registers database readiness, the EF Core outbox checks the signal named for its `DbContext` before resolving the context or accessing the database. Admission, reads, operator actions, and health probes fail while initialization is pending. After the startup delay, the worker waits for the outbox's readiness signal before its first sweep and before accepting immediate wake-ups. In-memory storage can proceed without a readiness signal.

| Setting | Default | Effect |
| --- | --- | --- |
| `EncryptContent` | `false` | Encrypt newly queued message content and attachments. Prefer `Notifications:Encryption:Enabled` in appsettings. |
| `Immediate` | `false` | Signal a sweep after a successful commit. Polling still recovers missed signals and finds scheduled retries. |
| `StartupDelay` | `00:00:00` | Time to wait after application startup before delivery or startup retention begins. Notifications queued during the delay remain pending until the first sweep. |
| `Interval` | `00:00:30` | Polling interval. |
| `WakeCapacity` | `32` | Maximum pending wake requests in immediate mode. |
| `BatchSize` | `100` | Maximum rows selected in each delivery or maintenance pass. |
| `MaxAttempts` | `3` | Attempt budget for a delivery cycle, including the first attempt. |
| `RetryDelay` | `00:00:30` | Base delay for exponential backoff. |
| `AttemptTimeout` | `00:00:30` | Default timeout for a transport attempt. |
| `LeaseDuration` | `00:05:00` | Length of a renewable claim. |
| `ArchiveAfter` | Unset | Archive eligible rows after this age, measured from completion. |
| `PurgeAfter` | Unset | Delete archived rows after this age, measured from archiving. |
| `StartupRetention` | `false` | Run a bounded retention pass before periodic delivery starts. |

Each sweep selects a bounded batch of due rows in queued-time order, with message ID as the tie-breaker. A worker claims each row when it is ready to deliver it. Competing workers can read the same candidate, and only the worker that wins the conditional claim can start the attempt. Multiple workers can complete different notifications out of order.

The worker renews the lease during delivery. An expired claim whose attempt never started can return to the queue. An expired claim after attempt start has an uncertain outcome. A worker cannot make an external provider call and a database update atomic. If it stops between the provider handoff and the outcome write, the outbox preserves that uncertainty.

Automatic retries after an unknown outcome require the original provider deduplication scope. A temporary rejection keeps that scope on the next scheduled retry. If the scope changes, the window closes, the retry budget runs out, or the provider permanently rejects a later attempt, the worker holds the notification as `Unknown` for review.

If a transport keeps running after timeout, the worker suspends new sends for that type and payload version on that host until the call exits. Other types remain eligible. The [Services dashboard](features-presentation-dashboard.md#services) shows worker execution history, health, and queue depth. [Background workers](common-utilities.md#background-workers)

## Operate the outbox

### Check transport and outbox health

The `Notifications` health check reports the shared outbox and each transport in one entry. It carries the `notifications` and `ready` tags. A transport that implements `IHealthCheck` contributes its result under its type key. To report reachability and authentication separately, return `HealthStatus` values under the `connection` and `authentication` data keys. Other transports report `Configured`, which confirms registration.

SMTP reports `InvalidConfiguration` when settings validation disables email. A missing credential provider or incompatible authentication policy can also make the registered transport `Unhealthy`.

With a named password, token, or certificate, readiness reads the last completed authentication result. It opens no connection and resolves no credentials. Initially `email.authentication` reads `Not tested` and the transport reports `Healthy`. A failure before relay authentication, such as a secret lookup failure, leaves that observation unchanged. Check the delivery attempt for the cause.

To test managed credentials explicitly, resolve `SmtpNotificationTransport` in a service scope and call `TestAuthenticationAsync`. The test has a five-second timeout and sends no mail.

```csharp
await using var scope = app.Services.CreateAsyncScope();
var transport = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();
var check = await transport.TestAuthenticationAsync(cancellationToken);
Console.WriteLine(check.Status);
```

Without a named credential, readiness runs the same active probe. It reports `email.connection` for the connection and `email.authentication` when the probe reaches authentication. With fake SMTP, the probe exercises the fake client.

The `outbox.status` and `outbox.description` fields show the storage result. The check reads up to one metadata row through the configured store with a five-second timeout. An empty outbox passes the check. The in-memory store reports healthy without a storage probe.

The combined check reports `Unhealthy` if the outbox is unreadable, its database is still initializing, or all transports are unavailable. It reports `Degraded` when the outbox is healthy and transport health needs attention, with at least one transport still available. A host readiness endpoint that filters by the `ready` tag uses this combined result.

A temporary transport outage leaves the outbox open for new valid messages. The worker applies its retry budget and delivery deadlines.

### Handle an SMTP outage

With valid SMTP settings and an available outbox, the host keeps accepting email while the relay is offline. The fake SMTP fallback is selected at setup when the relay host is blank. [Configure SMTP](#configure-smtp)

- **Brief outage.** A refused connection or an attempt rejected with a temporary SMTP `4xx` response schedules another attempt while the message has attempts remaining and its delivery window is open. The message stays `Pending`. By default, the worker makes three attempts total, with delays of 30 seconds after the first failure and 60 seconds after the second. Each retry runs on a worker sweep once the delay has elapsed. [Worker settings](#worker-configuration-and-guarantees)
- **Retry budget exhausted.** The outbox retains the message as `Failed`. After the relay recovers, `NotificationOutboxOperations.RetryAsync` or the opt-in operator API can start another retry cycle while the delivery window is open. A pending email that reaches its delivery deadline becomes `Expired`. [Operator API](#call-the-operator-api)
- **Unconfirmed send or attempt timeout.** A connection that drops during sending before confirmation leaves the message `Unknown`. The worker also records `Unknown` when an SMTP attempt reaches its timeout, including when a connection hangs before sending begins. The default timeout is 30 seconds and SMTP settings can override it. Check the relay before resending an `Unknown` message because the relay may already have accepted it.

If SMTP is the only transport and its [health check](#check-transport-and-outbox-health) reports a failure, a readiness endpoint such as `/readyz` that selects the `ready` tag can report `Unhealthy` while the application continues running.

### Use the dashboard

Reference `BridgingIT.DevKit.Presentation.Web.Notifications`. When the host has an enabled dashboard, authentication, and enabled Notifications, the dashboard discovers the page and adds it to navigation. Configure operator access through the dashboard's authorization settings. For example, with a registered authentication scheme named `ApplicationCookie`, configure the dashboard as follows.

```csharp
builder.Services.AddDashboard(options => options
	.Authorize(authorization => authorization
		.UseExistingScheme("ApplicationCookie")
		.RequireRole("Operations")));
```

Use the host's authentication and authorization middleware and call `app.MapEndpoints()`. Under the default dashboard path, open `/_bdk/dashboard/notifications`. The page, its data fragment, and its details route require authenticated operator access, even when the dashboard shell allows anonymous requests. [Dashboard setup](features-presentation-dashboard.md#register-the-dashboard)

The view defaults to active notifications and newest first. Filter by type, state, time range, and archive status. Search safe summaries within a date range of up to 31 days. **Load more** appends older matches and shows how many rows are loaded. **Rows per load** defaults to 50. Select 10, 25, 50, or 100 to start a fresh first batch with the same applied filters. A store with a lower read limit can offer smaller batches.

Select the info icon on a row or in the test notification confirmation to open **Delivery status** and inspect lease expiry, retry timing, and recipient counts. The dialog shows delivery metadata and omits stored message content.

### Enable the operator API

Reference `BridgingIT.DevKit.Presentation.Web.Notifications`. Register an authorization policy and add `AddEndpoints` to the host's notification registration. Use the host's authentication and authorization middleware and call `app.MapEndpoints()`. A host can expose the API alongside the dashboard or on its own.

```csharp
builder.Services.AddAuthorizationBuilder().AddPolicy("NotificationOperators",
	policy => policy.RequireAuthenticatedUser().RequireRole("Operations"));

builder.Services.AddNotifications(builder.Configuration, notifications => notifications
	.AddEmail()
	.AddEndpoints("NotificationOperators"));
```

The API is off by default. To control registration with a host setting, pass its value as the `enabled` argument to `AddEndpoints`.

### Send a test notification

Open **Tools** in the Notifications toolbar and select **Send test notification**. Pick a channel, fill in its fields or JSON payload, and select **Queue notification**. After the outbox accepts the message, use the confirmation's info icon to check its delivery status. The worker uses the configured transport, including fake SMTP when the host selects it for local testing.

Every registered notification type appears automatically. Email has recipient, subject, and message fields. Other types have a JSON payload editor. Supply the selected type's JSON fields. For example, the Teams message above accepts `{"channelKey":"reservations","text":"Test channel notification"}`. The dashboard supplies the notification ID.

Use `AddNotificationAlive<TMessage>` to replace the JSON editor with channel-specific inputs or to construct a message whose JSON contract cannot accept the submission ID. Use the supplied ID in the factory so repeating the same submission returns the original receipt.

```csharp
builder.Services.AddNotificationAlive<TeamsChannelMessage>("Teams",
	[new("channel", "Channel key", "reservations"), new("text", "Message", "Test channel notification")],
	(id, fields) => Result<TeamsChannelMessage>.Success(new(id, fields["channel"], fields["text"])));
```

### Call the operator API

All paths in the table are relative to `/_bdk/api/notifications`.

| Method and path | Behavior |
| --- | --- |
| `GET /` | Read a metadata page. Supports `type`, `state`, `archive`, `from`, `until`, `summary`, `cursor`, `take`, and `includeTotal`. |
| `GET /stats` | Count active notifications. |
| `GET /{id}` | Read metadata for one retained notification. |
| `POST /{id}/retry` | Requeue a failed or unknown notification with a new attempt budget if its delivery window is still open. |
| `POST /{id}/resolve?resolution=ClosedWithoutResend` | Close a failed, unknown, or partially accepted notification. Use `ConfirmedAccepted` when you can confirm acceptance independently. |
| `POST /{id}/archive` | Archive an accepted, canceled, expired, or resolved notification. |
| `DELETE /{id}` | Purge an archived notification, including its payload and binary parts. |

Keep filters the same when passing the returned `cursor` to the next request. The API treats `from` as inclusive and `until` as exclusive. Set `archive=archived` or `archive=all` to include archived rows. Use `includeTotal=true` to run a separate exact count and receive a `ResultPaged<T>` in the response.

Successful mutations return `204 No Content`. A missing row returns `404`, and a transition that the current state does not allow returns `409`. Investigate an `Unknown` result with the provider before retrying. An explicit retry can deliver a duplicate if the original attempt was accepted. For partial acceptance, resolve the original record and make any follow-up for rejected recipients a separate application decision.

### Set retention

Set `ArchiveAfter` to move eligible completed rows out of active history. The outbox retains their metadata, content, and original receipts. Resolve failed, unknown, or partially accepted notifications before archiving them.

Set `PurgeAfter` separately to remove archived rows after their archive age reaches the configured value. Purge deletes the receipt and content together. Once the row is gone, submitting the same ID can create a new notification.

### Enable auditing

Register auditing on the host and opt in on the notifications builder. This example captures admission and delivery.

```csharp
builder.Services.AddAuditing();
builder.Services.AddNotifications(builder.Configuration, notifications => notifications
	.AddEmail()
	.WithAuditing());
```

Use `WithAuditing(admission: true, delivery: false)` to capture admission alone. Use `WithAuditing(admission: false, delivery: true)` to capture delivery alone. [Application Auditing](features-application-auditing.md#explicit-contributor-selection)

- `notifications.admit` records the notification identity, type when known, correlation ID, and outcome. Matching replays are `Duplicate`. Validation failures and conflicting IDs are `Rejected` with a safe reason code. The original submission remains the cause of delivery.
- `notifications.deliver` records each started attempt, including retries and operator resends. It records the lifetime attempt number, committed outbox state, and transport disposition when available. A late transport response leaves the recorded outcome for that attempt intact. If lease loss prevents a write, the audit records `NotCommitted`.
- `notifications.recover-delivery` records the state committed when a worker recovers an expired lease for a started attempt. It uses the original admission link, correlation ID, and attempt number. The entry shows whether the outbox holds the delivery as `Unknown` or returns it to `Pending` for a safe retry.

Audit entries omit the payload and raw validation messages. If a stored audit link cannot be restored, the worker continues delivery and records `AuditHandoffUnavailable`. The delivery audit keeps the worker’s service identity and the notification’s correlation ID.

The outbox commits before the worker records recovery in audit storage. A process exit between those writes can leave a gap in the audit trail.

### Disable Notifications

Notifications is enabled by default. To disable it in an environment, set the following in that environment's configuration.

```json
{
	"Notifications": {
		"Enabled": false
	}
}
```

Call `Enabled(false)` at the start of the notifications builder to disable the feature in code. Call `Enabled()` to explicitly enable it. The fluent setting takes precedence over configuration.

```csharp
builder.Services.AddNotifications(builder.Configuration,
	notifications => notifications.Enabled(false).AddEmail());
```

When disabled, the host skips transport registration and omits the worker, dashboard page, and operator API.

## Switch from the email-only outbox

Initialize the fresh `__Notifications_Outbox` table through the host's schema setup. If you have outstanding mail, drain it through the previous deployment before switching. Keep a backup if you need the previous delivery history.

See the [notifications specification](specs/spec-application-notifications.md) for the design and acceptance criteria.

## Appendix

### Queue a print notification with a PDF strategy

Suppose your application needs to print a reservation ticket, but it only has the reservation data. Submit a print notification with the printer name and a template request. The print resolver selects a content strategy, and the worker later delivers the resulting PDF.

1. **The resolver chooses how to prepare the message.** `WithContentResolver<PdfPrintContentResolver>()` registers that decision for `PdfPrintMessage`. `Resolve` runs synchronously and returns a strategy or a failed `Result` for an unsupported request. If selection fails, admission stops before preparation.
2. **The strategy prepares the payload.** It uses the template name, reservation data, and culture to render a PDF, then returns the message with the PDF bytes. If the caller already supplied a PDF and queued the message without a template request, the strategy passes that message through.
3. **Notifications stores the payload for delivery.** Admission checks that the message has PDF content before committing it. A rendering or validation failure returns an error to the caller. After commit, the worker invokes the print transport with the stored PDF. Delivery retries reuse those same bytes.

The application supplies the PDF renderer and printer implementations. Register them with dependency injection and add the message type with its own content resolver.

```csharp
services.AddScoped<PdfPrintContent>();
services.AddNotifications(configuration, notifications => notifications
    .AddTransport<PdfPrintMessage, PdfPrintTransport>("pdf-print", configure: print =>
    {
        print.WithContentResolver<PdfPrintContentResolver>();
        print.Prepare = (_, message) => message.Pdf is { Length: > 0 }
            ? Result.Success()
            : Result.Failure(new ValidationError("A PDF is required."));
    }));
```

The resolver receives `PdfPrintContent` in its constructor. To give it more choices, register the additional strategies with dependency injection and add them as constructor parameters. The selected strategy does the rendering in `PrepareAsync` and accepts cancellation.

```csharp
public sealed record PdfPrintMessage(Guid Id, string Printer, byte[] Pdf = null)
    : INotificationMessage;

public sealed record ReservationTicket(string Reference);

public interface IReservationPdfRenderer
{
    Task<Result<byte[]>> RenderAsync(
        string templateName, ReservationTicket model, string culture, CancellationToken cancellationToken);
}

public interface IPdfPrinter
{
    Task<NotificationDeliveryOutcome> SendAsync(
        Guid notificationId, string printer, byte[] pdf, CancellationToken cancellationToken);
}

public sealed class PdfPrintContentResolver(PdfPrintContent content)
    : INotificationContentStrategyResolver<PdfPrintMessage>
{
    public Result<INotificationContentStrategy<PdfPrintMessage>> Resolve<TModel>(
        PdfPrintMessage message, NotificationTemplateRequest<TModel> request) =>
        request is null || request.Model is ReservationTicket
            ? Result<INotificationContentStrategy<PdfPrintMessage>>.Success(content)
            : Result<INotificationContentStrategy<PdfPrintMessage>>.Failure(
                new ValidationError("A reservation ticket is required."));
}

public sealed class PdfPrintContent(IReservationPdfRenderer renderer)
    : INotificationContentStrategy<PdfPrintMessage>
{
    public async Task<Result<PdfPrintMessage>> PrepareAsync<TModel>(
        PdfPrintMessage message, NotificationTemplateRequest<TModel> request,
        string culture, CancellationToken cancellationToken)
    {
        if (request is null)
            return Result<PdfPrintMessage>.Success(message);

        if (request.Model is not ReservationTicket ticket)
            return Result<PdfPrintMessage>.Failure(new ValidationError("A reservation ticket is required."));

        var pdf = await renderer.RenderAsync(request.TemplateName, ticket, culture, cancellationToken);
        return pdf.IsSuccess
            ? Result<PdfPrintMessage>.Success(message with { Pdf = pdf.Value })
            : Result<PdfPrintMessage>.Failure().WithErrors(pdf.Errors);
    }
}

public sealed class PdfPrintTransport(IPdfPrinter printer) : INotificationTransport<PdfPrintMessage>
{
    public Task<NotificationDeliveryOutcome> SendAsync(
        PdfPrintMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken) =>
        printer.SendAsync(context.MessageId, message.Printer, message.Pdf, cancellationToken);
}
```

Inject `NotificationService<PdfPrintMessage>` to queue a template request for this custom transport. New template requests require a resolver for the message type.

```csharp
var message = new PdfPrintMessage(printJobId, "front-desk");
var request = new NotificationTemplateRequest<ReservationTicket>(
    "reservation-ticket", new ReservationTicket("R-1042"), CultureOverride: "en-GB");

var receipt = await printNotifications.QueueTemplatedAsync(
    message, request, cancellationToken: cancellationToken);
```
