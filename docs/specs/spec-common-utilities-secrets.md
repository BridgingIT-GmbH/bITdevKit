---
created: 2026-12-13
status: implemented
---

# Secrets in Common.Secrets

See the [Secrets guide](../common-secrets.md) for provider registration, encryption, startup ordering, and management examples.

A host selects one secret provider. Applications read secrets by key, and authorized changes go to that same provider. A deployment can switch providers without changing consumers if the destination contains the keys they need. Operators can inspect and manage the store on the dedicated [Secrets dashboard](#secrets-dashboard).

## When to use Secrets

Use Secrets for credentials and sensitive material such as API keys, passwords, and private certificates. Keep ordinary settings such as service URLs, timeouts, and feature flags in [standard .NET configuration](../features-presentation-configuration.md). Storing those settings as secrets adds provider I/O, version history, retention, and encryption work where enabled.

Prefer [`ISecretProvider`](#reading-a-value) for application code. It reads a value on demand and keeps it redacted until the caller explicitly reveals it. Enable the [EF Core configuration provider](#ef-core-configuration-provider) when an existing library or options binding needs credentials through `IConfiguration`. Each load and reload reads the selected values, decrypts encrypted entries, and holds the resulting strings in memory. Limit the import to the smallest useful scope.

## Named secrets

As a developer, I want to configure one provider for the application so that every integration can use a key without registering it first.

Support text secrets such as passwords, API keys, connection strings, shared secrets, and OAuth client secrets. Support [binary secrets](#binary-secrets) such as certificates and other opaque bytes in the same store. Keep registration, providers, encryption, and `ISecretService` in `Common.Secrets`. Share secret values, metadata, change notifications, consumer declarations, and the configuration marker through `Common.Abstractions`. The read interface `ISecretProvider` stays in `Common.Utilities` so integrations can use `Result<T>` without importing the Secrets runtime. Enabling Secrets requires exactly one provider per host. A host that uses direct credentials alone needs no Secrets registration.

### Provider selection

Configure the provider once with `AddSecrets` through code, configuration, or both. For example, an application that manages credentials in its database can enable writes.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>()
    .AllowSecretOperations());
```

A deployment using Azure Key Vault can supply the same secret names in its vault. This example leaves writes disabled.

```csharp
services.AddSecrets(secrets => secrets
    .WithAzureKeyVault(vaultUri));
```

| Provider | Scope selected by the host |
| --- | --- |
| Configuration | A dedicated section containing secret values |
| Environment | Variables under a dedicated prefix |
| Files | A directory containing secret files, including mounted secrets |
| In memory | A separate store per host, optionally seeded with text or binary values |
| Factory | One asynchronous resolver receiving the requested key and access to dependency injection |
| Custom provider | Application-defined storage for the entire set of keys |
| [Azure Key Vault](#azure-key-vault-provider) | One vault accessed directly through `AzureKeyVaultSecretsProvider` in the optional `Infrastructure.Azure` package |
| [EF Core](#managed-secret-stores) | The secrets store in an application-supplied `DbContext` |
| [LiteDB](#managed-secret-stores) | The secrets collections in a registered LiteDB database |

The Configuration provider in this table reads application settings into Secrets. The optional [EF Core configuration provider](#ef-core-configuration-provider) works in the other direction. It makes stored secrets available to application configuration.

- Apply explicit fluent settings over configuration, then validate the provider selection after all modules have contributed. For a missing selection or conflicting selections at the same precedence, log a structured error, report **Configuration error** in Diagnostics, and keep the host running. Return typed failures for store operations without contacting a provider. Registration order cannot select the backend.
- Use the same key for consumption, inspection, and management. Scope every operation to the selected provider. Omit per-key registrations, aliases, source precedence, and fallback chains. A missing or unavailable key cannot trigger a lookup elsewhere.
- Use case-insensitive logical names and reject ambiguous names in the provider's scope. Keep database selection, paths, vault addresses, and configuration prefixes under host control. A caller cannot use a key to escape that scope.
- Keep provider startup dependencies independent of the store. A connection string or an encryption key needed to open the store cannot depend on a lookup in that store. Selecting another provider never copies values automatically.

Test the same consumer with `shipping-key` in a configuration section, an EF Core store, and a vault in separate hosts. Verify each host reads only its own provider. Put a matching value in application configuration and remove the database key. The EF Core host must report a missing secret. Register two conflicting providers at the same precedence in both orders. Verify the host starts, logs the conflict, and reads neither store.

### In-memory provider for tests

Use `WithInMemory()` for an empty store, a dictionary for initial text values, or a sequence of `SecretRecord` entries for text and binary data. When `Secrets:Provider` selects `InMemory` through configuration, copy the direct children of `Secrets:Values` once during initialization.

Keep changes local to the host. Require `AllowSecretOperations()` for writes, enable, disable and delete. Delete immediately and expose no history or recovery. Verify that two hosts built from the same registration can change and delete a key independently without mutating the original seed.

Leave encryption off by default. Support `WithInMemory(memory => memory.WithEncryption())` with or without text or binary seeds. Use the same `SecretEncryption` implementation for seeds, writes, reads, and [application strings](#application-string-encryption). Resolve keys asynchronously and publish the complete seed set only after protection succeeds. Keep provider health independent of the availability of individual keys.

- If encryption is enabled without a key source, generate a random 32-byte key per service provider. Never replace a missing, invalid, or unavailable configured key with an ephemeral key.
- Accept supplied master keys, an independent `IEncryptionKeyProvider`, or a [named wrapping certificate](#certificate-protection). Share the `Secrets:Encryption` settings when configuration selects `InMemory`. Honor explicit fluent overrides, including `WithEncryption(false)`.
- Keep the wrapped key in the host. Require revision checks for creation and rewrap. Support rewrapping after a certificate change within the host. Leave migration and retention to persistent stores.

Verify that separate hosts cannot decrypt one another's strings with generated keys or the same certificate. With identical explicit keys, verify that a second in-memory host can decrypt a saved application string for the same purpose. New hosts always start from their own seeds.

### Azure Key Vault provider

As a developer, I want to select an existing Azure Key Vault as the application's only secrets store and use the same lookup and management APIs as an EF Core deployment.

Provide `AzureKeyVaultSecretsProvider` in `Infrastructure.Azure`. Use the [Azure SDK SecretClient](https://learn.microsoft.com/en-us/dotnet/api/azure.security.keyvault.secrets.secretclient?view=azure-dotnet) directly. Keep the existing [configuration integration](../../src/Presentation.Configuration/ConfigurationBuilderExtensions.cs) independent. Selecting the vault requires no configuration import, database, Certificates, AccessTokens, or dashboard.

```csharp
services.AddSecrets(secrets => secrets
    .WithAzureKeyVault(vaultUri, credential)
    .AllowSecretOperations());
```

- Support [managed identity, federated workload identity, and an injected Azure `TokenCredential`](spec-common-utilities-access-tokens.md#azure-credentials) independently of AccessTokens. The example opts into writes. Omitting `AllowSecretOperations()` leaves the vault read-only through DevKit. Vault permissions apply independently to each operation.
- Map the requested name directly to a vault secret. Use the current version for normal [text and binary reads](#reading-a-value). Retrieve a specific historical value only to perform an authorized restore. Preserve vault-issued version identifiers, content types, enabled state, and expiration.
- Use paged vault metadata for names, versions, and deleted secrets. A caller with permission to read an individual key can use it without listing the vault. If listing is denied, report a partial view and keep permitted lookups available.
- Route writes, metadata changes, deletion, and recovery through `ISecretService`. Use the vault's [native soft-delete policy](https://learn.microsoft.com/en-us/azure/key-vault/general/soft-delete-overview). Confirm completion before reporting a deletion or recovery as complete. Never issue a purge, run local retention, or apply DevKit's database encryption settings to the vault.
- Return sanitized DevKit failures for invalid names, missing values, access denial, throttling, and provider outages. Never substitute a configuration value or expose raw Azure responses.

Exercise the provider with a controlled Azure client. Verify that a direct read makes no list call, a denied listing leaves that read usable, and a disabled write makes no mutation call. Cover binary round trips, version restore, denied recovery, and pending operations. Confirm that registration adds no managed-store maintenance worker.

### Reading a value

Expose `ISecretProvider.GetAsync(name, cancellationToken)` for text and `GetBinaryAsync(name, cancellationToken)` for bytes. Use [DevKit Results](../features-results.md) for all new public service, provider, and factory operations, including management. Return `Result<T>` for a value and `Result` for operations with no payload.

```csharp
Result<SecretValue> result = await secrets.GetAsync("shipping-key", cancellationToken);

if (result.IsSuccess)
{
    var apiKey = result.Value.Reveal();
}
```

- For typed reads, expose sensitive text only through `SecretValue.Reveal()`. Include version, sensitivity, content type, and UTC expiration when known. Redact values in `ToString()`, automatic structured logging, and serialization, including when nested in a result. Provide an explicit [display path for non-secret values](#non-secret-values).
- Resolve each key through the selected provider. Distinguish an absent secret, an explicitly empty string, a provider failure, and a known expiration. Use typed, sanitized errors and never attach a secret to a failed result. Propagate caller cancellation.
- Preserve the supplied string, including whitespace. Consumers apply their [authentication policy](spec-common-utilities-access-tokens.md#authentication-defaults). Resolving a secret does not send an application request or load a consumer's certificate or token.

Verify that an existing key resolves without an individual declaration. A missing key returns a typed failure without creating a record. Test empty, whitespace-only, and nonempty values separately. Confirm that reading a sensitive test value from the typed result requires `Reveal()` and that serializing the result leaves it out.

### Non-secret values

As a developer, I want to mark a public key identifier managed alongside a credential as safe to display. Use this exception for values that share the credential's lifecycle. Keep general application settings in ordinary configuration.

Default `IsSecret` to `true` for every value. Accept `IsSecret = false` through the service, seeds, and authorized dashboard writes. Include the flag in version metadata. Use a DevKit-specific [Azure Key Vault tag](https://learn.microsoft.com/en-us/azure/key-vault/secrets/about-secrets#secret-tags) on each version. The host can trust this flag only if tag writers are authorized to disclose values. Treat absent, untrusted, or malformed classification as secret. A provider that cannot preserve the flag must report that limitation.

```csharp
Result<SecretInfo> result = await secretService.SetAsync(
    "shipping-key-id", "demo-key-01", isSecret: false, cancellationToken: cancellationToken);
```

- Treat sensitivity and encryption as independent. Both kinds of value follow the same store encryption, authorization, expiration, and retention policies.
- Keep lists, history, status, audit entries, metrics, and management results metadata-only. Show the classification in the dashboard. An authorized operator can explicitly view the current non-secret text value. Verify the current version and its classification together on the server before rendering the value as escaped text. Refuse disclosure if the version changed or cannot be verified. Never trust a flag sent by the browser or a previous list result.
- Provide `SecretValue.GetDisplayValue()` for explicit display and structured logging. It returns non-secret text or a redaction marker. Ordinary reads and writes never automatically log values. Follow the [request profiling redaction pattern](../../src/Presentation.Web/Profiling/Requests/RequestProfilingMetadataCapture.cs) for sensitive fields. Integrations still redact credentials, authorization headers, private keys, and certificate material. Show only metadata for binary payloads.

#### Changing sensitivity

Changing a secret to non-secret requires the caller to supply the value again through `SetAsync` with `IsSecret = false`. Create a new version. Reject attempts to change an existing version's classification through a metadata update. The dashboard must leave the replacement field blank and require explicit input. Never prefill it with the stored value.

Each `SetAsync` defaults to secret, even when replacing a non-secret value. Historical versions retain their own classification. `RestoreVersionAsync` copies the selected version's classification along with its value and accepts no sensitivity override.

Test a public identifier followed by a sensitive replacement. A stale dashboard row must not expose the new value. Reject a flag-only change from code and a direct dashboard request without creating a version. Resubmit the value with `IsSecret = false` and verify that only the new version becomes visible. Restore the sensitive version and confirm that display and logging redact it again. Keep both values out of status, audit events, and metrics.

### Binary secrets

Follow the [Key Vault secret model](https://learn.microsoft.com/en-us/azure/key-vault/secrets/about-secrets). A version has one value and an optional `ContentType`. Text and binary values share the same names, version history, expiration, authorization, and encryption rules. The byte overloads handle encoding for the caller. A binary secret needs no separate registration or certificate-specific store.

```csharp
Result<SecretInfo> write = await secretService.SetAsync(
    "shipping-pfx", pfxBytes, contentType: "application/x-pkcs12", cancellationToken: cancellationToken);
Result<BinarySecretValue> read = await secretProvider.GetBinaryAsync("shipping-pfx", cancellationToken);
```

| Value | Content type | Representation in Key Vault and configuration seed data |
| --- | --- | --- |
| Ordinary text | Optional | Original string, including whitespace |
| Arbitrary bytes | `application/octet-stream` by default | Base64 |
| PFX or P12 | `application/x-pkcs12` | Base64 |
| PEM | `application/x-pem-file` | Original PEM text |

- Accept `ReadOnlyMemory<byte>` in the binary overload of `ISecretService.SetAsync`. Take a copy for storage. Only an explicit `BinarySecretValue.Reveal()` returns a caller-owned byte array. Mutating either array must leave the stored and cached value intact.
- Use the [Key Vault certificate content types](https://learn.microsoft.com/en-us/troubleshoot/azure/application-gateway/troubleshoot-application-gateway-key-vault-certificate) and the [Azure CLI `file-encoding=base64` tag](https://learn.microsoft.com/en-us/cli/azure/keyvault/secret?view=azure-cli-latest#az-keyvault-secret-set) for binary uploads. Recognize PFX secrets even without the CLI tag. Decode exactly once. Never infer encoding by inspecting an unmarked string. Reject a type mismatch before a text consumer can use binary data as a credential.
- EF Core and LiteDB can persist the decoded bytes directly under the store's [encryption policy](#encryption-at-rest). Preserve content type, encoding, and exact value through restore and re-encryption. A [registered certificate](spec-common-utilities-certificates.md#certificates-from-secrets) can import the material in memory.
- Check the [Key Vault 25 KB limit](https://learn.microsoft.com/en-us/azure/key-vault/secrets/about-secrets) on the value sent to Azure, including Base64 expansion. Return a typed error for invalid encoding, excessive size, or an unsupported binary operation. Never truncate a value or switch providers.
- Exclude bytes and their encoded forms from diagnostic serialization, errors, telemetry, audit events, and dashboard responses. The Secrets page can show content type. An authorized binary replacement submits new bytes through the service. Never return the stored file for preview or download.

Round-trip synthetic data containing zero bytes and invalid UTF-8, a PFX, a PEM, and text that resembles Base64. Verify the content type and exact value after restart, restore, and key rotation. Verify that a failed write preserves the current version and disclosure tests cover both raw and encoded data.

## Secret operations

As a developer, I want to manage every secret in the configured store from code or the dashboard, with one switch controlling writes through both entry points.

- Keep store writes disabled by default. `AllowSecretOperations()` enables writes for the entire provider. Enabling the dashboard alone grants no write access. Ordinary text and binary lookups, permitted metadata reads, and [local cache operations](#local-cache-operations) work in either mode.
- Expose `ISecretService` in `Common.Secrets` for application code, including workers without a dashboard. Route every dashboard secret operation through this service. Return `Result` or `Result<T>` with typed, sanitized failures. A management result never includes a stored secret value.
- Enforce the switch before every application or dashboard change to stored data. A disabled operation returns a typed failure without invoking the provider's write path. The built-in [EF Core seed task](#ef-core-development-seeding) can initialize missing keys independently. It grants no permissions to callers of the service, including custom startup tasks.
- Apply enabled operations uniformly to all keys in the provider's scope, including keys created outside the application and keys with no known consumer. The provider determines which operations it supports. A read-only provider cannot become writable by enabling the switch. Report unsupported operations explicitly.
- Enforce [dashboard permissions](#dashboard-permissions) in addition to the switch. Never make application code depend on a web request or dashboard registration. Secret operations do not grant access to the external encryption keys.

Test a host with two existing keys and no declarations for either. With the switch off, both lookups succeed and attempts to change either key through code or a dashboard POST leave the store untouched. Enable operations and verify that an authorized dashboard change is visible to an application caller and a service change is visible on the dashboard. Repeat the service test with no web host.

### Setting a secret from code

Register `ISecretService` with `AddSecrets`. Enable writes with `AllowSecretOperations()` on a writable provider. Pass the application configuration once to `WithEntityFramework<TDbContext>`. Each option is independent. This example enables [encryption](#configuring-encryption), [seeding](#ef-core-development-seeding) and the [configuration provider](#ef-core-configuration-provider).

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef
        .WithEncryption()
        .WithSeeds()
        .WithConfigurationProvider())
    .AllowSecretOperations());
```

Inject `ISecretService` into an application service or worker. Call `SetAsync` to create a key or replace its current value. The proposed `Result<SecretInfo>` returns metadata for the new version, including its identifier, without echoing the supplied value.

```csharp
Result<SecretInfo> result = await secretService.SetAsync("shipping-key", newApiKey, cancellationToken);
```

For managed stores, the simple overload checks the revision observed at the start of the write. When editing a key previously inspected through `GetInfoAsync`, pass the observed revision to the overload that accepts `expectedRevision`. Reject a conflicting write without creating a version.

### Service operations

Expose the selected provider's supported operations through `ISecretService` and the Secrets page. Keep value retrieval on `ISecretProvider`. Both interfaces use the same provider and key names.

| Method | Behavior | Requires `AllowSecretOperations()` |
| --- | --- | --- |
| `ListAsync` | Return one page of key metadata and a continuation token when more results exist. | No |
| `ListDeletedAsync` | Page through deleted names, deletion times, and recovery deadlines. | No |
| `GetInfoAsync` | Inspect an individual key's metadata. | No |
| `ListVersionsAsync` | List retained versions and their metadata without retrieving their values. | No |
| `RefreshAsync` | Read one key from the selected provider and update its local cache entry when caching is enabled. | No |
| `InvalidateAsync` | Evict one local entry without reading the provider. | No |
| `InvalidateAllAsync` | Evict all Secrets entries on this host without enumerating the provider. | No |
| `SetAsync` | Create or replace a text or binary value with an optional description and UTC expiration. | Yes |
| `RestoreVersionAsync` | Copy a retained version into a new current version with the [original sensitivity](#changing-sensitivity). | Yes |
| `DisableAsync` | Block consumption while retaining the stored value. | Yes |
| `EnableAsync` | Remove the disabled state. Preserve expiration and other validity checks. | Yes |
| `DeleteAsync` | Remove the name from normal use and start the provider's [recovery period](#deletion-and-recovery). | Yes |
| `RecoverAsync` | Recover the deleted name and its retained versions before the deadline. | Yes |
| `RewrapEncryptionKeyAsync` | Update the single wrapped master key after an RSA key change. | Yes |
| `MigrateToCertificateAsync` | Convert retained raw-key and plaintext payloads using previous keys scoped to this call. | Yes |
| `ReEncryptAllAsync` | [Migrate stored values](#encryption-key-rotation-and-migration) to the active encryption key. | Yes |

The host implements [local cache operations](#local-cache-operations) for every provider, including read-only providers. For store operations, follow the [DevKit storage capability pattern](../../src/Application.Storage/Documents/DocumentStoreProviderCapabilities.cs). The dashboard offers only supported operations. The service checks support independently and returns a typed failure for an unsupported operation. Enabling writes cannot grant permissions at the backing store. Distinguish an unsupported operation from a denied one.

| Provider | Operations |
| --- | --- |
| EF Core | Support all listed operations, including certificate migration and rewrap. Follow the [shared secret lifecycle](#secret-lifecycle) for setting values and controlling availability. |
| LiteDB | Follow the same lifecycle as EF Core. Support all listed operations except certificate migration and rewrap. |
| [Azure Key Vault](#azure-key-vault-provider) | Let the vault handle encryption. Support the listed operations except `ReEncryptAllAsync`, certificate migration and rewrap, subject to vault permissions. Preserve [native secret versions](https://learn.microsoft.com/en-us/dotnet/api/overview/azure/security.keyvault.secrets-readme?view=azure-dotnet) and vault retention. |
| Configuration, environment, and files | Read-only through DevKit. Restrict metadata to the selected scope. |
| In memory | Read and list current values, write, enable, disable, and delete immediately. Support certificate rewrap when configured. |
| Factory and custom providers | Expose the operations the implementation supports. A lookup-only resolver need not enumerate keys. |

Verify that an enabled service can replace a writable provider's key and read the replacement by the same name. Repeat with secret operations disabled, an unsupported operation, and a denied write. Each failure leaves the original value untouched. Never send a Key Vault purge request or expose **Re-encrypt all** for a vault.

### Optional DevKit Auditing

Keep authorization store-wide. Select [DevKit Auditing](../features-application-auditing.md#explicit-contributor-selection) with `WithAuditing(bool reads = true, bool writes = true)` on the Secrets builder. Neither registration grants write access. Leave capture off unless the host selects the source and enables a recorder. Join the current execution or start one for the operation. Respect suppression and preserve the original result or cancellation if recording fails.

- Record one observation per public text, binary, untyped, refresh, or display request. Count cache hits and callers sharing a load separately. Use the final outcome after type and disclosure checks.
- Record each attempted change through `ISecretService`, including denied writes. Record re-encryption, migration, and rewrapping once per store operation. Mark a partially failed migration as failed and include only the failure count. Exclude health checks, metadata queries, local cache eviction, and internal provider work.
- Record the operation, time, actor when available, correlation ID, and bounded result code. For a valid name use resource type `Secret` and the SHA-256 digest of its normalized UTF-8 name. Include returned numeric or GUID version identifiers when available. Exclude raw names, revisions, descriptions, provider messages, values of any classification, encrypted payloads, and encryption keys.
- Verify stored audit documents for cache hits, a type mismatch, a denied change, and a successful replacement. Verify independent read and write selection, suppression, and operation without a recorder.

## Managed secret stores

As an operator, I want to supply and replace the application's credentials through the Secrets page so that the host can manage its own secrets without an external vault.

Keep the shared storage code in `Common.Secrets` and the optional dashboard in `Presentation.Web`. Both managed providers support the same secret lifecycle, supplied master keys, and application strings. Certificate protection and the two associated maintenance calls require EF Core.

| Provider | Package | Databases |
| --- | --- | --- |
| `EntityFrameworkSecretsProvider<TDbContext>` | `Infrastructure.EntityFramework` | SQL Server, PostgreSQL, SQLite |
| `LiteDbSecretsProvider` | `Infrastructure.LiteDB` | LiteDB |

- Constrain `WithEntityFramework<TDbContext>` and the EF provider to `DbContext, ISecretsContext`. The host exposes `SecretNames`, `SecretVersions` and `SecretEncryptionKeys` as public sets on its [Secrets context](../../src/Infrastructure.EntityFramework/Secrets/ISecretsContext.cs). Apply each entity's mapping with `[EntityTypeConfiguration]` so EF Core discovers the tables and indexes without a host mapping call. The application owns [code-first migrations](../adr/0007-entity-framework-core-code-first-migrations.md). Use a separate dependency injection scope per operation.
- For LiteDB, reuse [DevKit's database registration](../../src/Infrastructure.LiteDB/Configuration/LiteDbDatabaseServiceCollectionExtensions.cs) and [native provider pattern](../../src/Infrastructure.LiteDB/Storage/Documents/LiteDbDocumentStoreProvider.cs). Initialize dedicated collections and indexes without EF Core or relational migrations. Preserve the [existing prerelease restriction](../../src/Infrastructure.LiteDB/Repositories/LiteDbContext.cs). The currently pinned development build requires explicit host acknowledgement and disposable test data.
- For both providers, project metadata for lists and status without retrieving values. Apply the [encryption policy](#encryption-at-rest) before persistence. In every mode keep sensitive values and encryption keys out of logs, audit records, diagnostic events, and dashboard responses. Follow the [non-secret display rules](#non-secret-values) for explicitly classified text.
- Increment the logical version on every value replacement. Use optimistic concurrency for changes from either entry point. Check the revision read by the caller so an intervening edit, disable, or deletion cannot be overwritten by a stale submission. Return a typed conflict and let the caller reload. Changes to storage encryption preserve the logical version.

```csharp
services.AddLiteDbDatabase(options => options.ConnectionString = "integrations.db");
services.AddSecrets(secrets => secrets
    .WithLiteDb()
    .AllowSecretOperations());
```

Run the same provider contract tests against SQL Server, PostgreSQL, SQLite, and LiteDB. Verify lookup, secret operations, restart persistence, encryption, and re-encryption. Check provider logs, the audit trail, and dashboard responses for disclosure in both storage modes. Verify that a host using configuration alone needs neither database package nor a dashboard.

### EF Core database readiness

When the host registers [`IDatabaseReadyService`](../../src/Common.Abstractions/IDatabaseReadyService.cs), use `typeof(TDbContext).Name` for the Secrets database. The [creator](../../src/Infrastructure.EntityFramework/Database/DatabaseCreatorService.cs) or [migrator](../../src/Infrastructure.EntityFramework/Database/DatabaseMigratorService.cs) signals when that context is ready. Secrets never sets the signal or runs migrations. An unrelated context cannot release or delay this provider.

**Secrets must never access the database while its context is pending or faulted.** Check readiness before resolving a context for store work, opening a connection, checking connectivity or schema, or executing a command. Apply this rule to every entry point, including retries, manual refreshes, configuration reloads, [seeding](#ef-core-development-seeding), retention and bulk re-encryption. A timeout never grants access.

| Entry point | While waiting for the database |
| --- | --- |
| `ISecretProvider` reads and `ISecretService` store operations | Return a typed `SecretsNotReady` failure immediately. Never report a missing key, cache the failure or queue a write for later. |
| [Configuration source](#ef-core-configuration-provider) | Contribute no EF paths. Defer the first load even if the host requests a reload. |
| Secrets dashboard | Show **Waiting for database** without querying the store. Show a sanitized reason if initialization faults. |
| [Global Secrets health check](#provider-health) | Return `Unhealthy` immediately using the readiness state alone. Leave liveness and per-key health unchanged. |
| Initialization, seeding and maintenance | Wait asynchronously for the named context with host cancellation. Log a sanitized error on fault or timeout. Resume when the context becomes ready. |

Let the host start. The migrator can run after `ApplicationStarted`, so waiting during host construction would prevent it from running. Once ready, initialize without restarting. If the host has no readiness service, use the existing schema directly. Handle a missing schema as provider unavailability. During configuration construction, the absence of a built service provider does not establish that the host has no readiness service.

#### Provider availability during seeding

Without seed entries, make the provider available as soon as the database is ready. With seed entries, show **Seeding** until this host finishes its initial [seed pass](#ef-core-development-seeding). During that pass only the seed task can access the Secrets tables through DevKit. It must still check database readiness. Keep application and dashboard operations at `SecretsNotReady`, the global provider check at `Unhealthy`, and maintenance paused. Defer certificate loads and other dependent work until the provider becomes available.

After the pass, publish one initial snapshot if the host enabled the configuration source. Allow normal operations and resume deferred loads. Log individual seed failures and show them in Diagnostics. A failed entry leaves its key subject to the [ordinary lookup rules](#unavailable-secrets) and does not keep the provider unavailable. A database fault or unusable store configuration still blocks access.

#### Readiness checks across databases

On SQL Server, PostgreSQL and SQLite, delay migration and mark a different context ready. Count Secrets connection attempts and commands separately from migration traffic. Exercise all entry points concurrently, including a forced refresh, a reload and a health check. Assert **zero connection attempts and zero commands** while pending, after a wait timeout and after a fault. Verify immediate typed failures and no delayed writes. Signal readiness for the correct context and verify recovery, seed creation and configuration publication. Repeat with no seeds, with no readiness service over an existing store, and with host shutdown during the wait.

### Capacity and indexes

Design each managed store for **100,000 distinct secret names**. At the default retention limit that means up to **500,000 versions**, including current values. Treat these numbers as a performance target. A store can grow beyond them.

Use a narrow metadata table for names and a separate table for versions. The proposed EF Core schema follows the [database-generated numeric ID pattern](../../src/Infrastructure.EntityFramework/Storage/Documents/Entities/StorageDocumentDimensionName.cs) and [indexed paging and expiration guidance](../adr/0036-keyset-and-filtered-indexes-for-ef-documents.md).

| Access pattern | Proposed key or index | Query behavior |
| --- | --- | --- |
| Identify a secret | Generated 64-bit integer primary key `SecretId` | Reference the name once from all versions. Keep the ID internal. |
| Lookup, seed, and page by name | Unique index on bounded `NormalizedName` | Normalize input once using the same case-insensitive rules on all providers. Preserve original spelling for display. Compare indexed values directly and enforce uniqueness in the database. |
| Read a value or its history | Composite primary key `(SecretId, VersionNumber)` | Store the current version number on the name row. Seek directly to one version for a lookup. Restrict history and pruning to that name. |
| Find upcoming expirations | Index on `(ExpiresAtUtc, SecretId)` on current metadata | Seek by UTC range, breaking ties by ID. Exclude null expirations from the index where supported. |
| Find deleted names due for removal | Index on `(RecoverUntilUtc, SecretId)`, filtered to deleted names where supported | Seek to due rows in deadline order for each [worker batch](#retention-worker). |
| Count and migrate versions | Index on `(EncryptionKeyId, SecretId, VersionNumber)` | Group counts by key ID, including plaintext, and page through eligible versions in stable order. |

- Keep current status, revision, expiration, and display metadata on the name row. Update it atomically with version insertion and retention. Keep text, binary data, ciphertext, and encryption key material out of all index keys and included columns.
- Project only the requested metadata for lists and history. Use read-only EF Core projections and fetch only the requested payload on a value read. Use one bounded query per page without per-row lookups. Keep aggregate counts separate from page retrieval.
- Page `ListAsync` using an opaque continuation token and the last normalized name. Support indexed name-prefix filtering. A deep page must seek to the cursor. Return a typed failure if the token belongs to another filter or provider. For remote stores, preserve provider continuation semantics.
- Use [native LiteDB indexes](../../src/Infrastructure.LiteDB/ChangeHistory/LiteDbChangeHistoryStorage.cs) for equivalent lookups and ordered reads. Keep listable metadata separate from payloads. Bound memory and transaction sizes during seeding, expiration checks, and re-encryption.

Verify on SQL Server, PostgreSQL, file-backed SQLite, and LiteDB with synthetic data at 10,000 and 100,000 names. Fill the five retained versions with a mix of text and binary values. Measure hit, miss, replacement, first and deep pages, one key's history, expiration range, and re-encryption batches. Record p95 latency, database calls, rows examined, memory, and index sizes. Inspect query plans or provider diagnostics. Fail qualification if selective lookups scan the store, later pages reread all preceding rows, or metadata queries materialize payloads. Report full-store counts and migration costs separately.

### EF Core configuration provider

As a developer, I want existing code that uses `IConfiguration`, section binding, or options to read EF Core secrets without calling a separate secret service.

Implement the read-only [`IConfigurationSource` and `ConfigurationProvider`](https://learn.microsoft.com/en-us/dotnet/core/extensions/custom-configuration-provider) in `Infrastructure.EntityFramework`. Opt in with `WithConfigurationProvider()` on the EF Core Secrets registration. Use the same configuration root, registered context, encryption settings and startup sequence for web and worker hosts.

```csharp
var configuration = builder.Configuration;

builder.Services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef
        .WithEncryption()
        .WithConfigurationProvider()));
```

Attach the empty source to the supplied configuration during registration. Defer database work until the host can resolve its readiness service and [complete initialization](#provider-availability-during-seeding). The source contributes no paths while waiting for the database or seeding. Settings read once at startup cannot pick up a later publication. Use `IOptionsMonitor<T>` or read the values after the first snapshot.

```csharp
var value = configuration["my-key"];
var apiKey = configuration["Shipping:ApiKey"];
var shipping = configuration.GetSection("Shipping").Get<ShippingOptions>();
```

Supply the database connection, store mapping and [encryption settings](#configuring-encryption) through earlier sources or code. Resolve the registered context in a fresh scope per load. Never build a temporary service provider or read the store's own bootstrap settings back from its secrets. Keep the existing configuration package free of EF Core dependencies.

Use the store's current-version rules and decryption logic. Setting an `IConfiguration` entry must never write to the database. Store changes still require [`ISecretService` and `AllowSecretOperations()`](#secret-operations).

#### Import scope

Passing `configuration` to `WithEntityFramework<TDbContext>` alone publishes no values to `IConfiguration`. With `WithConfigurationProvider()` enabled, the source imports all active text values by default, including sensitive text. `IsSecret` controls disclosure in DevKit and does not filter the import. Exclude binary secrets by default, including PFX files. Read them through `GetBinaryAsync`.

For a shared or large store, filter the stored names with `WithPrefix` inside `WithConfigurationProvider`.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef
        .WithEncryption()
        .WithConfigurationProvider(provider => provider
            .WithPrefix("Shipping--"))));
```

Match the prefix case-insensitively on the [indexed stored name](#capacity-and-indexes) before fetching or decrypting payloads. Preserve the prefix when mapping the name. The example still supplies `configuration["Shipping:ApiKey"]` from `Shipping--ApiKey` and excludes `my-key` from this source. The filter leaves direct secret lookups and dashboard access unchanged.

#### Configuration keys

Use the [Key Vault configuration convention](https://learn.microsoft.com/en-us/aspnet/core/security/key-vault-configuration?view=aspnetcore-10.0) for portable names. Preserve a single hyphen. Map each double hyphen to `ConfigurationPath.KeyDelimiter` (`:`). Also accept native colon-delimited EF Core names. Apply this mapping only when publishing configuration. Direct secret lookups and dashboard operations keep the stored name.

| Stored name | Configuration lookup without a prefix filter |
| --- | --- |
| `my-key` | `configuration["my-key"]` |
| `Shipping--ApiKey` | `configuration["Shipping:ApiKey"]` |
| `Shipping:ClientSecret` | `configuration.GetSection("Shipping")["ClientSecret"]` |
| `Shipping--Carriers--0--ApiKey` | `configuration["Shipping:Carriers:0:ApiKey"]` |

- Match paths case-insensitively. Support [nested sections and indexed collection binding](https://learn.microsoft.com/en-us/dotnet/core/extensions/configuration#binding-hierarchies). Preserve empty strings and whitespace. An absent key returns `null` when no other provider supplies it.
- If two current names such as `Shipping--ApiKey` and `shipping:apikey` map to the same path, omit that path and log a sanitized configuration error. Reject empty path segments. Keep unrelated paths usable regardless of database row order.
- Follow [ordinary .NET provider precedence](https://learn.microsoft.com/en-us/dotnet/core/extensions/configuration-providers). A later source wins. Place environment variables last for the [DevKit override convention](../features-presentation-configuration.md#provider-order). An omitted path can expose an earlier setting. Direct `ISecretProvider` reads always use the selected store exclusively.

#### Loading and refresh

- Publish eligible, enabled, unexpired current values only. Exclude deleted keys. Decrypt before publishing and never expose ciphertext or fall back to an older version. Configuration consumers receive ordinary strings. Anyone able to enumerate configuration can read those strings. Keep them out of DevKit configuration dumps, logs, metrics, and dashboard responses regardless of the path name.
- Build a case-insensitive snapshot in bounded, read-only batches and publish it atomically. Use the [indexed store queries](#capacity-and-indexes) without a query per key. Indexer reads and options binding must issue no SQL. Keep this snapshot separate from the [on-demand secret cache](#refresh-and-availability).
- Load automatically after [database initialization and any seeding](#provider-availability-during-seeding). An earlier `IConfigurationRoot.Reload()` cannot bypass either step. Remove withdrawn paths and stop serving a value at its known expiration. On a failed load, log a sanitized error, publish no EF values, keep the host running and allow recovery on reload.
- After a committed local change through the service or dashboard, update only the affected configuration paths. Recheck the prefix, mapped name collisions and eligibility, including on disable, deletion and recovery. Publish changes atomically and notify subscribers. Never reload the entire store per write.
- Include the results of the [development seed task](#ef-core-development-seeding) in a single publication for the batch. Never run migrations or seed from configuration reads.

Polling for external changes is off by default. After initialization, use `IConfigurationRoot.Reload()` for a manual refresh or set a positive interval with `ReloadEvery`. Each poll respects [database readiness](#ef-core-database-readiness) and the configured prefix. The interval applies only to the configuration snapshot. It leaves the [on-demand cache](#refresh-and-availability) and [certificate checks](spec-common-utilities-certificates.md#operational-defaults) unchanged.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef
        .WithEncryption()
        .WithConfigurationProvider(provider => provider
            .ReloadEvery(TimeSpan.FromMinutes(5)))));
```

With two hosts sharing a database, replace a key through the first host. Verify its configuration updates immediately. With polling off, verify the second host issues no periodic queries and sees the change on explicit reload. Enable the five-minute interval and verify the next poll publishes a replacement to `IOptionsMonitor<T>`. Advance the clock during migration and seeding and verify no poll accesses the database.

Test SQL Server, PostgreSQL, and SQLite with the table above. Verify binding to nested options and arrays, both provider orders, collisions, encrypted values, and an empty database. Replace, disable, expire, and delete keys, then verify the effective configuration and reload notifications. Test schema creation after an initial failure. Verify that EF contributes no values when the source is omitted and that configuration writes never create secret versions.

Repeat with `WithPrefix("Shipping--")`. Verify that only the matching text rows are fetched and decrypted, including mixed-case names. Confirm that neither a matching binary secret nor its Base64 representation appears in configuration. Repeated indexer reads must leave the database query count unchanged.

### EF Core development seeding

As a developer, I want to supply a few initial secrets in code or configuration so that a fresh development database works without manual dashboard entry.

Call `WithSeeds()` to read the `Secrets:Seeds` array from the configuration passed to `WithEntityFramework<TDbContext>`. An absent or empty array supplies no seeds. Without this opt-in, the host ignores seed configuration. Binary seeds accept the same [content types and encodings](#binary-secrets) as a service write. Supply bytes in code or an encoded `Value` and `ContentType` in configuration.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef
        .WithSeeds()));
```

```json
{
  "Secrets": {
    "Seeds": [
      { "Key": "shipping-user", "Value": "demo-user" },
      { "Key": "shipping-key", "Value": "demo-key" },
      { "Key": "shipping-key-id", "Value": "demo-key-01", "IsSecret": false }
    ]
  }
}
```

For code-only registration, supply disposable development values directly.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(ef => ef
        .WithSeeds(seeds => seeds
            .Add("shipping-user", "demo-user")
            .Add("shipping-key", "demo-key")
            .Add("shipping-key-id", "demo-key-01", isSecret: false))));
```

Register one built-in [DevKit startup task](../features-startuptasks.md) for `EntityFrameworkSecretsProvider<TDbContext>` when seeding is requested. Seed data initializes the selected store once per startup. Configuration reloads do not trigger writes and consumers always read from the selected provider.

- Allow the task to create missing keys even when `AllowSecretOperations()` is off. Restrict this permission to the registered seed pairs. Application and dashboard writes still require [secret operations](#secret-operations).
- Create each missing key atomically. Retries and concurrent hosts must produce only one initial version. Skip existing keys, including disabled, expired, and [soft-deleted](#deletion-and-recovery) entries. Preserve their values, metadata, and version history.
- Apply normal key validation and the store's [encryption policy](#encryption-at-rest). Preserve explicitly empty strings and reject a missing value. Accept optional `IsSecret` on each pair. The task emits no values in logs, errors, audit events, or dashboard responses.

Defer the entire seed task, including checks for existing keys, until [the Secrets database is ready](#ef-core-database-readiness). The [startup task runner](../../src/Application.Utilities/StartupTasks/StartupTasksService.cs) starts after `ApplicationStarted` and runs tasks concurrently. Task order alone cannot guarantee that a credential is ready for an earlier consumer. Never rely on these seeds to open the database or load a certificate needed before the host starts.

Pause seeding after the first insert. Verify that even an existing key returns `SecretsNotReady`, an explicit configuration reload exposes no EF paths, and no dependent certificate load runs. Complete the pass with one invalid entry. Verify one initial configuration publication, successful access to valid keys, automatic certificate loading, and a sanitized diagnostic for the failed entry. Confirm that the provider check returns `Healthy` when the store is accessible despite that failed entry.

Test both forms on SQL Server, PostgreSQL, and SQLite. Start two hosts against a fresh database with secret operations disabled. Verify each seeded key has one version and `ISecretService.SetAsync` fails. Enable operations, replace one key from code, and restart with the original seeds. Verify the replacement remains current and the restart creates no additional version.

### Secret lifecycle

Use the [Azure Key Vault secret model](https://learn.microsoft.com/en-us/azure/key-vault/secrets/about-secrets) as the reference for EF Core and LiteDB. Express the behavior through the shared DevKit contracts. Keep Azure SDK dependencies in `Infrastructure.Azure`.

- A key has a current version. Setting a new value creates a new version. Expose a provider-issued version identifier, creation and update timestamps, enabled state, and optional expiration as metadata. Consumers need only the key name.
- Resolve the current version and apply the same usability checks in DevKit across providers. Disabling the current value or reaching expiration must never silently select an earlier version. Re-encrypting storage does not create a new logical version.
- A delete targets the secret name. Remove it from ordinary lookup immediately. Keep audit history free of recoverable values.

Verify that disabling a key blocks reads and that enabling an expired key does not make it usable. Race a dashboard edit against a service update using the same revision on each managed store. Expect one successful update and one conflict. Delete the key and verify that subsequent lookups fail.

#### Version history and restore

- Each successful `SetAsync` or `RestoreVersionAsync` creates a new current version. Both text and binary reads check only that version. Return a typed failure if it is unavailable, disabled, or expired, even when an older version remains usable.
- EF Core and LiteDB retain the latest five versions per key by default, including the current version. Make the limit configurable per store with a minimum of one. Prune the oldest excess versions as part of a successful write. A failed write must leave the current value and retained history intact. Key Vault controls its own retention.
- Use `ListVersionsAsync` for the dashboard's version history. Show the version identifier, current marker, timestamps, state, and expiration. Follow the [Key Vault version listing](https://learn.microsoft.com/en-us/rest/api/keyvault/secrets/get-secret-versions/get-secret-versions?view=rest-keyvault-secrets-2025-07-01) pattern. Return metadata only.
- An authorized restore copies the selected value within the provider. Require `AllowSecretOperations()` and apply the same write and concurrency checks as a replacement. A missing or pruned version cannot be restored. Keep the value out of management results, audit events, and browser responses.
- Apply the store's [encryption policy](#encryption-at-rest) to every retained version. In plaintext development mode, the retained history also contains plaintext. Include all retained versions in encryption key counts and migration.

Write six versions of one EF Core or LiteDB key. Expect versions two through six. Restore version three and verify that version seven is current, the value matches version three, and five versions remain. Confirm that a failed restore creates no version and a disabled current version prevents reads. Repeat after re-encrypting all retained versions and removing the previous encryption key.

#### Deletion and recovery

EF Core and LiteDB follow the [Key Vault soft-delete model](https://learn.microsoft.com/en-us/azure/key-vault/general/soft-delete-overview). Retain a deleted name and all its versions for **seven days by default**, configurable per store. Record the deletion time and recovery deadline in UTC at deletion. Azure Key Vault supplies its own retention policy and deadline.

- Remove the key immediately from store reads and ordinary lists. Invalidate the deleting host's [cached value](#refresh-and-availability) immediately. Other hosts observe the deletion on their next provider read. Reserve the name until permanent removal. Neither a write nor a startup seed can recreate it. Ordinary secret expiration alone never starts deletion.
- Show a **Deleted** view on the Secrets page using `ListDeletedAsync`. Return metadata and the recovery deadline only. Offer **Recover** while eligible. Require `AllowSecretOperations()` for [explicit recovery](https://learn.microsoft.com/en-us/rest/api/keyvault/secrets/recover-deleted-secret/recover-deleted-secret?view=rest-keyvault-secrets-2025-07-01) through `RecoverAsync`. Preserve the current version, history, sensitivity, enabled state, and expiration. Recovery creates no new version.
- At the deadline, reject recovery even when cleanup is delayed. Show the pending removal until the provider releases the name. Offer no manual purge through DevKit. Include recoverable versions in encryption key counts and re-encryption until removed.

#### Retention worker

Register one periodic `SecretsRetentionWorker` per host using EF Core or LiteDB. Derive it from DevKit's [`BackgroundWorkerService`](../../src/Common.Utilities/Hosting/BackgroundWorkerService.cs) and follow the [audit retention worker](../../src/Application.Auditing/Maintenance/AuditRetentionWorker.cs) pattern. The worker enforces the stored recovery deadlines independently of `AllowSecretOperations()`. It exposes no public purge API. The [Azure Key Vault provider](#azure-key-vault-provider) delegates cleanup to Azure.

- Wait for host startup and database readiness. For EF Core, also wait for [initial seeding](#provider-availability-during-seeding) to finish. Use `TimeProvider`, a fresh scope per sweep, and the host cancellation token. Start with the [audit retention defaults](../../src/Application.Auditing/Maintenance/AuditRetentionOptions.cs) of a five-minute interval, 100 names per batch, and at most ten batches per sweep. Make these limits configurable.
- Use the [recovery deadline index](#capacity-and-indexes) to select due names without loading any payloads. Recheck the deletion state, revision, and deadline inside the transaction. Remove the name and all its versions atomically. Skip a stale candidate if another host recovered, replaced, or removed it. A failed batch leaves unfinished work eligible for a later sweep.
- Report the worker through the shared [Services dashboard and BackgroundWorkers health check](../features-presentation-dashboard.md#services). Record duration, removed names and versions, skipped candidates, and failures with sanitized reasons. Emit no values or per-name metric labels.

With a controlled clock, delete a disabled key with five versions. Verify that reads fail, seeding skips the name, and recovery just before the deadline preserves all five versions and the disabled state. Delete again, pause the worker, and verify that recovery fails at the deadline. Restart two workers against the same store and confirm a single removal, no orphaned versions, and safe name reuse. Exercise a stale batch after recovery and retry a failed batch.

### Encryption at rest

Select encryption through the EF Core or LiteDB store builder. Neither the environment name nor the hostname selects the storage format. Explicit fluent values override configuration.

| Store configuration | Behavior |
| --- | --- |
| Encryption omitted, empty settings, or a blank key placeholder without explicit enablement | Allow plaintext writes with a warning. |
| `WithEncryption(false)` or `Secrets:Encryption:Enabled=false` | Allow plaintext writes with a warning. |
| Valid active key or configured key provider with encryption enabled or implicit | Encrypt writes and reject ordinary reads of plaintext records. |
| `WithEncryption(true)` or `Secrets:Encryption:Enabled=true` without a usable key | Reject configuration. |
| Malformed nonempty key or inconsistent key identifiers | Reject configuration. |

When rejecting store configuration, log the reason without exposing key material. Keep the host running and block access to the affected store, including seeding and maintenance. Never fall back to plaintext after a configuration error.

Treat an empty development key as absent. Reject it when encryption is explicitly enabled. Never derive a key from an empty string or substitute a built-in key. Accept empty placeholders in the Secrets configuration adapter before invoking the [shared key parser](../../src/Common.Utilities/Security/EncryptionKeyConfiguration.cs). Leave other features' key validation unchanged.

In plaintext mode, use disposable development credentials. Anyone with access to the stored values or their backups can read them. Log a warning once at startup and display **Encryption disabled** on the Secrets page. Keep dashboard permissions and redaction in force.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>());
```

For encrypted storage, supply the key independently of the managed store. Use a [named wrapping certificate](#certificate-protection) for EF Core or supply a master key through protected configuration, a mounted key file, or a custom [`IEncryptionKeyProvider`](../../src/Common.Abstractions/Security/IEncryptionKeyProvider.cs). The database connection and key provider must be usable before resolving any managed secret. Follow [OWASP guidance on separating keys from stored data](https://cheatsheetseries.owasp.org/cheatsheets/Cryptographic_Storage_Cheat_Sheet.html#separation-of-keys-and-data).

#### Configuring encryption

Configure encryption on the EF Core provider inside `WithEntityFramework<TDbContext>`. The LiteDB builder accepts the same encryption options. Apply the final settings to seeds, service writes, dashboard writes, and every retained version.

Call `WithEncryption()` to bind `Secrets:Encryption` from the configuration passed to `WithEntityFramework<TDbContext>`. Encryption works without seeding. Calling `WithSeeds()` alone does not bind encryption settings.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef
        .WithEncryption()));
```

Use the [shared key settings](../../src/Common.Utilities/Security/EncryptionKeyConfiguration.cs). Supply actual Base64 values through protected host configuration. Each key must decode to 32 bytes. Keep historical keys available for reads.

```json
{
  "Secrets": {
    "Encryption": {
      "Enabled": true,
      "ActiveKeyId": "current",
      "Keys": {
        "current": "<Base64 active key>",
        "previous": "<Base64 previous key>"
      }
    }
  }
}
```

In code, follow the [Notifications builder](../../src/Application.Notifications/Builder/NotificationRegistrationExtensions.cs). Supply the active ID and an `IReadOnlyDictionary<string, byte[]>` of raw keys. Explicit fluent keys replace the configured key set as a unit.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(ef => ef
        .WithEncryption(enabled: true, activeKeyId: "current", keys: keys)));
```

For externally managed keys, resolve both the active key and previous keys through a provider.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(ef => ef
        .WithEncryptionKeyProvider<MyEncryptionKeyProvider>()));
```

- Use the [keyed encryption helper](../../src/Common.Utilities/Security/EncryptionHelper.Keyed.cs) with [AES-256-GCM](../../src/Common.Utilities/EncryptionHelper.cs). Derive the purpose from a stable, unambiguous encoding of the store identity, normalized secret name, version, content type, encoding, and sensitivity. Encrypt with the active key. Resolve the recorded key ID when decrypting.
- Record the storage format per value. Never interpret ciphertext as plaintext, including when encryption is disabled for new writes. While encryption is active, only migration can read plaintext records.
- A failed key lookup, unavailable key, or failed authentication of an encrypted value returns a typed, sanitized failure. Never retry a failed encrypted write in plaintext or overwrite the last stored value on failure.

Write both a seed and an application value using configuration, then read them with the same keys supplied through code. Verify that historical versions remain readable after a key change. Test omitted settings, a blank key, and disabled encryption on local and hosted development hosts. Confirm the warning and dashboard state, then require encryption and verify that missing and blank keys prevent database access. With encryption enabled, confirm that the stored record excludes the test value. Swap encrypted payloads across names or versions, change the sensitivity flag on a stored record, corrupt a payload, and remove an active or historical key. Verify each affected operation fails without exposing data or changing the write mode.

#### Certificate protection

Select one independent key source per store. The Azure integration supports Key Vault as a direct Secrets provider only. Do not provide a Key Vault bootstrap adapter for SQL. The host owns the sources behind ordinary configuration and custom key providers.

- EF Core accepts `WithEncryptionCertificate(currentName, historicalNames)` or `CertificateName` and `HistoricalCertificates` under `Secrets:Encryption`. Fluent selection wins. Reject competing sources, blank names and history without a current name. Require a working key when encryption is explicitly enabled. Disabling encrypted writes never changes existing payloads or grants access to ciphertext without the corresponding key.
- Register the current name for encryption and decryption and previous names for historical decryption only. Use the [certificate registry](spec-common-utilities-certificates.md#rotation-by-integration). Reject direct and indirect dependencies on the protected store. Require the RSA private key, RSA-OAEP-SHA256, at least 2,048 bits, and Key Encipherment if Key Usage is present. Use SHA-256 over SubjectPublicKeyInfo as the key fingerprint.
- Map one independently retained row at slot 1 of `__Secrets_EncryptionKeys`. Store a format version, permanent `cert-v1-` key ID, public key fingerprint, wrapped bytes, and conditional-write revision. Apply the database readiness gate before all accesses. Plaintext and supplied master key modes never query this table.
- On first encryption in an empty store, generate a random 32-byte master key. Wrap it together with a SHA-256 context digest binding the format domain, store identity, key ID and fingerprint. Verify a private-key round trip before committing the unique insert. A competing initializer must use the winner. Never replace a damaged wrapper. Only an explicit migration can provision one for existing data.
- Keep owned unwrapped key buffers only while operations use them. Share concurrent unwraps only for matching wrappers and certificate bindings. Release leases and clear owned buffers on every exit. Keep key material, ciphertext, string purposes and secret values out of diagnostics.
- Resolve the certificate-protected master key once per configuration page or migration batch. Check each encrypted value against its recorded key ID and purpose. Release the key after each batch and verify the binding again for the next one.
- Same-key renewal requires no write. While only an explicit historical key matches, allow decryption and block new encryption. Authorized `RewrapEncryptionKeyAsync` verifies and replaces one wrapper by revision without changing stored versions or application strings. Retain the matching private key for each required backup.
- To migrate from supplied keys, require `AllowSecretOperations()`, check all supplied key IDs before provisioning and use `MigrateToCertificateAsync(previousKeys)`. Reject supplied key IDs using the reserved certificate prefix. Scope the old provider to migration. Resume conditional replacements after failure. The [operator procedure](../common-secrets.md#move-a-master-key-deployment-to-certificate-protection) covers external fields and recovery.

#### Application string encryption

Register `ISecretEncryptionService` with `AddSecrets`. `EncryptAsync(plaintext, purpose, cancellationToken)` and `DecryptAsync(ciphertext, purpose, cancellationToken)` return `Task<Result<string>>`. Require a nonblank purpose of at most 256 UTF-8 bytes and at most 1 MiB of UTF-8 plaintext. Preserve exact text. Bind the versioned `bdk1.` envelope to the store identity and a separate application purpose domain. Authenticate the recorded key and reject substitutions or malformed input.

Both methods require encryption on EF Core, LiteDB, or the [in-memory provider](#in-memory-provider-for-tests) and respect readiness. Return `SecretEncryptionDisabled` for plaintext mode and `SecretUnsupported` on other stores, including direct Key Vault. Neither call needs management permission. Neither creates a named entry. The first encryption may provision the wrapped key. Application code owns authorization, retention and migration of its ciphertext.

Report mode and last observed wrapper state without accessing keys during dashboard refreshes or health requests. Count string, wrap, unwrap and rewrap operations by provider and outcome and measure durations in milliseconds. Audit provisioning, migration and rewrap. Allow explicit encryption through the [Secrets dashboard](#secrets-dashboard). Keep decryption and key export unavailable through the web interface.


### Encryption key rotation and migration

As an operator, I want to change the key protecting stored credentials without changing any partner credentials or their expiration dates.

- Use one active key for new encrypted writes. Make a new key available to every host sharing the store before selecting it as active. Continue to resolve earlier keys by their recorded IDs for reads. Retain the keys needed to restore backups, following the [Blob Storage rotation guidance](../features-storage-blobs.md#compression-and-encryption-behaviors).
- Changing the active key or enabling encryption affects new writes only. Startup, ordinary reads, and background tasks never rewrite existing records.
- Show record counts by key ID and a separate plaintext count on the Secrets page. Derive counts from storage metadata without fetching secret values. Never expose configured or stored key material.
- Offer **Re-encrypt all** through [`ISecretService`](#secret-operations) with `AllowSecretOperations()` enabled. Apply the [dashboard operation safeguards](spec-common-utilities-certificates.md#operational-actions), including server-side authorization, confirmation, and auditing. Require encrypted writes and a usable active key. Never offer bulk decryption.
- Include every retained version. Encrypt plaintext records and re-encrypt records protected by historical keys. Skip records already protected by the active key. Preserve the secret value, logical version, and expiration. A migration can encrypt a plaintext record even when encryption prevents consumers from reading it.
- Report migrated, skipped, and failed counts. Leave a failed record unchanged and identify the affected secret name and safe reason, such as a missing historical key. Never overwrite a concurrent edit. Retrying the operation skips completed records.

Start with one plaintext record and one encrypted under key A. Activate key B and write a third record. Verify that counts show one record in each group. Run **Re-encrypt all** without key A and confirm that the affected record remains intact. Restore A and retry. Verify that all three records now use B, that the values, versions, and expiration dates are unchanged, and that running the operation again rewrites nothing.

## Consumers

Keep direct credential configuration available independently of Secrets. An integration can also request a secret by name and handle the result internally.

```csharp
services.AddHttpClient("shipping")
    .Configure(c => c.WithApiKeyFromSecret("shipping-key"));
```

| Consumer | When it needs the secret |
| --- | --- |
| [Certificates](spec-common-utilities-certificates.md#certificates-from-secrets) | Resolve certificate material, a password, or both when loading or reloading a named certificate. |
| [AccessTokens](spec-common-utilities-access-tokens.md#oauth-discovery-and-client-authentication) | Use `WithClientSecretFromSecrets(key)` to resolve an OAuth client secret when acquiring or renewing a token. |
| [HTTP Clients](spec-common-utilities-http-clients.md) | Resolve an API key or Basic password for an outgoing request. |
| [Broadcasting](spec-common-utilities-access-tokens.md#shared-secret-rotation) | Resolve the active shared secret for sending and receiving. |
| SMTP | Resolve the configured password when authenticating a new session. |

Preserve the [secret rotation rules](spec-common-utilities-access-tokens.md#secret-rotation). A failed lookup cannot silently become an empty credential or an anonymous request.

## Refresh and availability

Load values on demand through `ISecretProvider`. Use a bounded in-memory cache per host for text and binary secrets. Keep this in `Common.Secrets` without a dependency on `Application.Caching` or distributed coordination. Never preload this cache or populate it from a listing, health probe, dashboard refresh, or the separate [EF Core configuration snapshot](#ef-core-configuration-provider).

| Selected provider | Default value cache lifetime |
| --- | --- |
| Configuration, environment, in memory | Disabled |
| Files, EF Core, LiteDB | 1 minute |
| Azure Key Vault | 5 minutes |
| Factory and custom providers | Configurable, disabled unless enabled by the host |

Configure the cache once for the selected provider. Use `Enabled(false)` for a fresh provider read on each successive lookup.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>()
    .WithCache(c => c
        .Enabled(true)
        .WithLifetime(TimeSpan.FromMinutes(2))));
```

- Cache successful lookups by normalized key. Bound both the entry count and retained bytes. Eviction may cause an early provider read. A value larger than the cache budget can still be returned without caching it.
- Use an absolute lifetime measured from the provider read. A cache hit never extends it. Check known secret expiration on every lookup and stop using the entry at the earlier of the two deadlines. The first request after eviction or expiry reads the provider again.
- Share one in-progress read among independent callers for the same key. Check for [circular dependencies](spec-common-utilities-access-tokens.md#circular-dependencies) before joining that read. Cancelling one caller ends only its wait. Never let a late read repopulate an entry invalidated during that read.
- After a successful change to a stored secret through the service or dashboard, invalidate the affected local entry before reporting success. Update the [local configuration snapshot](#loading-and-refresh) when enabled and trigger [automatic certificate checks](spec-common-utilities-certificates.md#rotation) for affected registrations. An operation already using a value may finish with it.
- Other hosts and changes made directly at the source follow the cache lifetime for direct lookups. Each host refreshes independently without Broadcasting or distributed invalidation. For immediate visibility across hosts, disable caching and read from a provider that exposes the change immediately.
- Always verify [non-secret display eligibility](#non-secret-values) against the current provider version. A cached non-secret value cannot authorize display.

The [existing Key Vault configuration integration](../../src/Presentation.Configuration/ConfigurationBuilderExtensions.cs) loads values into application configuration. A configuration lookup sees the latest value published by that provider. [Key Vault configuration refresh](https://learn.microsoft.com/en-us/aspnet/core/security/key-vault-configuration?view=aspnetcore-10.0#reload-secrets) requires a reload or a configured polling interval.

Use a controlled clock and two hosts sharing a store. Start ten lookups for the same uncached key and verify one provider call per host. Replace the value on one host. Its next lookup sees the replacement. Verify the other host refreshes on its first lookup after the deadline, even under continuous use. Repeat with caching disabled, a shorter secret expiration, a delayed read racing deletion, and enough binary entries to force eviction.

### Local cache operations

As an operator, I want to pick up a changed credential on one host before its cache lifetime expires. Expose the following operations through `ISecretService` and the [authorized Secrets page](#dashboard-permissions). All three operate on the receiving host. They leave the stored value, version history, other hosts, issued tokens, and existing certificate leases untouched.

| Action | Service call | Behavior |
| --- | --- | --- |
| Refresh | `RefreshAsync(name, cancellationToken)` | Bypass the cached value and share an in-progress provider read for this key. On success, return `Result<SecretInfo>` with metadata only. With caching disabled, perform the read without retaining the value. |
| Invalidate | `InvalidateAsync(name, cancellationToken)` | Remove the entry and return `Result`. The next lookup reads the provider. An absent entry is already invalidated. |
| Invalidate all | `InvalidateAllAsync(cancellationToken)` | Clear this host's Secrets cache and return the number of evicted entries as `Result<int>`. Never fetch keys or values as part of this action. |

Show the host, cache state, remaining lifetime, last refresh time, and last outcome or sanitized failure. Keep the remaining cache lifetime separate from the secret's own expiration. A manual refresh failure returns a typed error and cannot extend the prior entry's lifetime. Evict a value the provider reports as missing, deleted, disabled, or expired. Invalidation must prevent earlier in-flight reads from refilling the cleared entries.

Verify all three actions with `AllowSecretOperations()` off, two hosts, and an external value change. Refresh on one host and verify only that host sees the replacement immediately. Invalidate one key and then all entries. Check the eviction count, verify zero provider calls during eviction, and confirm the next lookup reads once. Repeat while a delayed read is completing. Verify that every action leaves store writes and health unchanged.

### Unavailable secrets

Individual key availability is diagnostic only. Missing, disabled, deleted, expired, or unreadable values and failed key refreshes have no effect on readiness or liveness. This applies even when a required integration references the key. Only the [provider health check](#provider-health) reports store availability. Never register per-key checks or derive provider health from key lookups.

- If no usable value is available, return a typed failure to the caller. Stop the operation that requires the credential. Never extend the [cache lifetime](#refresh-and-availability) after a failed read or switch to anonymous authentication.
- Record the failure in sanitized logs, metrics, and the [Secrets dashboard](#secrets-dashboard) when enabled. If a lookup blocks an integration, report that dependency failure in the integration's Diagnostics as well. A lookup failure alone cannot change a consumer's health status. Independent observations such as a certificate expiring, a token issuer rejecting a request, or an external endpoint returning an error still follow that integration's policy.
- Health probes never resolve a secret or trigger a refresh. The [retention worker](#retention-worker) reports its own lifecycle through `BackgroundWorkers`.

With a reachable store, test a missing key, a disabled key, an expired value, and access denied to one key. For both required and optional consumers, verify a typed failure and a diagnostic event with unchanged health. Confirm that an unrelated unhealthy check remains visible.

## Provider health

When a host calls `AddSecrets`, register one global `IHealthCheck` named `Secrets` with tags `ready` and `secrets`. Follow the [idempotent registration pattern](../../src/Application.Storage/Files/FileStorageHealthCheckServiceCollectionExtensions.cs). The check contributes to readiness independently of either dashboard, secret operations, caching, or the number of keys. It never affects liveness or prevents host startup. A host without Secrets registers no check.

Follow the [file storage provider contract](../../src/Application.Storage/Files/IFileStorageProvider.cs). The global check calls `ISecretProvider.CheckHealthAsync(cancellationToken)` once per evaluation and maps the awaited DevKit `Result` to a health status. Bound the probe with a timeout and propagate caller cancellation. Never list keys, fetch values, mutate the store, exercise the value cache, or require write permissions.

| Provider | Availability probe |
| --- | --- |
| EF Core | While [database readiness](#ef-core-database-readiness) is pending or faulted, or while [seeding](#provider-availability-during-seeding), report `Unhealthy` without opening the store. Once available, verify access to the metadata schema without reading records or creating storage. Include `__Secrets_EncryptionKeys` when certificate encryption is active. A missing table fails the check. An empty table passes. |
| LiteDB | Open the configured store and verify access to the secret metadata schema without loading records or creating storage. |
| Azure Key Vault | Check connectivity to the configured vault using the [Key Vault health endpoint](https://learn.microsoft.com/en-us/azure/key-vault/general/private-link-diagnostics#query-the-healthstatus-endpoint-of-the-key-vault). This measures reachability. It does not establish access to a particular key or require list permission. |
| Files | Check access to the configured directory without opening individual secrets. |
| Configuration, environment, and in memory | Verify the selected source is initialized and usable. An empty store is valid. |
| Factory and custom provider | Use a provider-level probe or a host-supplied callback. Never invent a test key. If availability cannot be assessed, return an unsupported result and report `Degraded`. |

Report `Healthy` when the provider is available. Report `Unhealthy` for invalid provider selection, unusable store configuration, a provider outage, or a probe timeout. A successful subsequent probe clears an outage. Log failures and recovery with the provider kind and a safe reason. Exclude key names, credentials, connection strings, and raw provider errors from health output.

Verify one global entry with repeated registrations of the same provider. Test an empty store and a store with 100,000 keys. Both require one provider check and zero key reads or listings. Take the provider offline with a warm value cache, verify readiness becomes unhealthy while the host stays live, then restore it and verify recovery without a key read. Repeat without a dashboard and with writes disabled.

## Monitoring

As an operator, I want to see which integrations an unavailable secret affects without seeing the secret itself.

- Provide status, structured logs, and metrics independently of either dashboard page. Track the selected provider, known consumers, cache state, refresh outcomes, and sanitized failures.
- Keep sensitive values out of status snapshots, errors, diagnostic events, metric tags, and dashboard responses. Reading status must not resolve a value. Use bounded metric tags such as provider, operation, and outcome. Exclude individual names, versions, and content types. Keep [non-secret display](#non-secret-values) separate from page refresh.
- Verify that the next request uses a locally replaced API key and a remote change follows the cache lifetime. Rotating an OAuth client secret leaves a usable bearer token intact until renewal. Check successful and failing operations for disclosure using a recognizable test value.

## Secrets dashboard

Register **Secrets** as its own page in the `bdk` navigation group in `Presentation.Web`. Follow the [Caching page registration](../../src/Presentation.Web.Caching/Dashboard/DashboardPageProvider.cs) pattern. Use a separate route under the configured dashboard path and keep the page's filters and selection independent of [Integrations](spec-common-utilities-access-tokens.md#integrations-dashboard). Either page can be enabled on its own. Register Secrets once even when several modules use it.

- Show the latest [global provider health](#provider-health) result, check time, and safe reason separately from key availability. Show **Not checked** before the first result. Link to the [Health page](../../src/Presentation.Web/Health/Dashboard/Pages/Content.cshtml) when available. Refreshing Secrets never runs another probe.
- Identify the [selected provider](#provider-selection) and its supported operations. [Page through key metadata](#capacity-and-indexes) with name filtering, including keys without an application consumer. Show content type, sensitivity, availability, expiration, and last refresh outcome. If listing is unavailable, label the view as partial and show only known keys.
- Show [version history](#version-history-and-restore), the [Deleted view and recovery deadlines](#deletion-and-recovery), and [local cache status and actions](#local-cache-operations) where supported. For EF Core and LiteDB, show the encryption mode, plaintext count, counts by key ID, and permitted [re-encryption](#encryption-key-rotation-and-migration) actions.
- Include provider diagnostics and recent sanitized failures on this page even when Integrations is absent. Link known consumers to their [integration details](spec-common-utilities-access-tokens.md#dependency-links) when available and authorized. An incoming link opens the requested key's metadata, without revealing its value or refreshing the credential.
- Group **Encrypt string**, **Generate master key** and **Invalidate all** under the manager-only **Tools** menu beside Refresh on both tabs. Keep single-key actions in the key details.
- Offer **Generate master key** for development. On each opening, generate 32 random bytes with Web Crypto in the browser and display the Base64 value. Copy only on explicit request. Clear the displayed and copyable value on dismissal and page exit. Never send it to the host, persist it, or change the active key. If generation fails, show an error and disable copying.
- Offer **Encrypt string** to authorized managers when the current provider supports application string encryption and encryption is enabled. Disable it while waiting for the database. Submit the exact text and purpose via an antiforgery-protected POST to `/secrets/encrypt-string`. Call `ISecretEncryptionService.EncryptAsync` and show the copyable ciphertext only in the dialog. Clear the plaintext after success and clear all fields and results when dismissed. Never include these values in URLs, saved browser preferences, logs, or the action audit. Record the host as the target.
- Read metadata through `ISecretService`. Keep **Refresh**, **Invalidate**, and **Invalidate all** separate from routine page refreshes. Apply [dashboard permissions](#dashboard-permissions) to every action and require `AllowSecretOperations()` for store changes.

Test Secrets alone, Integrations alone, and both together under a custom dashboard path. Verify that only enabled pages appear in navigation. Open a key directly from a certificate, return to its consumer, and verify that each page retains its own filters. Browsing and automatic refresh must never fetch a secret value, change the credential cache, or contact a dependent API.

### Dashboard permissions

Follow the [dashboard authorization filter](../../src/Presentation.Web.Caching/Dashboard/CacheDashboardAuthorizationFilter.cs) and [certificate operation safeguards](spec-common-utilities-certificates.md#operational-actions). Use the dashboard group's read policy and one configurable management policy. Without a management policy, keep the Secrets page metadata-only.

| Dashboard action | Required access |
| --- | --- |
| Browse key metadata, cache status, expiration, version history, and deleted keys | Read policy |
| Explicitly view current [non-secret text](#non-secret-values) | Read and management policies |
| Generate a development master key in the browser | Read and management policies, independent of provider readiness, encryption mode and `AllowSecretOperations()` |
| Encrypt an application string | Read and management policies and an encryption-enabled provider, independent of `AllowSecretOperations()` |
| Refresh, invalidate, or invalidate all on the current host | Read and management policies, independent of `AllowSecretOperations()` |
| Create, replace, enable, disable, delete, recover, restore, or re-encrypt | Both policies, `AllowSecretOperations()`, and provider support and permission |
| Reveal sensitive values, download binary payloads, or purge deleted keys | Unavailable to every role, including administrators |

- Enforce the policies on the server, including direct requests. Validate antiforgery tokens for operational POSTs. Mark responses `no-store`. Keep application calls independent of dashboard authorization.
- Confirm replacement, disable, delete, recovery, version restore, bulk re-encryption, and **Invalidate all**. Identify the affected key or host scope without including the value.
- Audit allowed and denied operations with the actor, action, key or scope, time, outcome, and correlation ID. Include explicit non-secret value views. Never audit the value.

Test a reader, a manager with writes disabled, and a manager with writes enabled. Only managers may view non-secret text. A direct unauthorized request or a POST without a valid antiforgery token must fail before invoking the provider. Verify audit outcomes and check every response for sensitive values. Repeat a permitted application write in a worker without dashboard registration.
