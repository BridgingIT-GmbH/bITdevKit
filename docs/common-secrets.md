<img class="bdk-doc-icon" src="assets/features/secrets.svg" width="32" height="32" alt="" align="right">

# Secrets

> Read and manage named credentials, protect SQL secrets with a master key or certificate, and encrypt application strings.

[TOC]

## Overview

Give your application a credential name such as `shipping-key`. You can use a disposable API key in tests, store it in SQL Server on premises, and switch to Azure Key Vault in production. The code that uses the key stays the same.

Install `BridgingIT.DevKit.Common.Secrets` in the host and call `AddSecrets` once. You can look up any name in the selected store without registering individual keys.

- [Read an API key](#basic-usage) or [send it with an HTTP client](#use-the-key-in-an-http-client).
- [Choose a provider](#choose-a-deployment) or [encrypt an application field](#encrypt-a-string-without-creating-a-secret).
- [Inspect keys in the dashboard](#use-the-secrets-dashboard), [run console commands](#use-secrets-from-the-console), or [generate a master key](#supply-a-master-key).
- [Audit reads and writes](#audit-secret-reads-and-writes) and review [Appendix A. Security and Compliance](#appendix-a-security-and-compliance) before deployment.

## Challenges

A credential can be missing, expired, or temporarily unavailable while the database starts. Importing every credential into application configuration also makes the values available to any code that can enumerate settings.

## Solution

Read credentials by name when you need them. Each lookup returns a [Result](./features-results.md) from the selected provider. You can handle a missing key without accidentally falling back to an old value from another store.

For libraries that require `IConfiguration`, [limit the import to a prefix](#ef-core-configuration-import). The EF Core provider waits for [database readiness](#ef-core-startup) before loading values.

## Key Features

- Read text or binary data by name. Call `Reveal()` when you need the value.
- [Cache credentials](#cache-and-refresh) on each host until they expire.
- [Enable writes](#write-permissions-and-concurrency) for application code and the [Secrets dashboard](#use-the-secrets-dashboard).
- [Manage secrets in the terminal or browser](#use-secrets-from-the-console) and [generate a master key](#supply-a-master-key).
- [Audit reads and writes](#audit-secret-reads-and-writes), including cache hits.
- [Test encryption](#test-encryption-without-a-database) without a database.
- [Restore a previous version](#version-history-deletion-and-recovery) or [rotate an encryption key](#rotate-a-key-or-migrate-plaintext) with EF Core.
- [Check provider availability](#readiness-and-diagnostics) separately from individual key failures.

## Architecture

Inject the service that fits your task.

| Task | Service to inject |
| --- | --- |
| Read a text or binary value | `ISecretProvider` exposes `GetAsync` and `GetBinaryAsync`. |
| List keys, refresh the cache, or change a value | `ISecretService` returns metadata and checks write permissions. |
| Encrypt or decrypt a field in your own records | `ISecretEncryptionService` returns a `Result<string>`. |
| Check availability and supported operations | Call `GetStatus()` on `SecretStatusProvider`. |

## Use Cases

Use Secrets for passwords, API keys, OAuth client secrets, and private certificate material. Keep service URLs, timeouts, and feature flags in [application configuration](./features-presentation-configuration.md).

| Integration | Use a secret to |
| --- | --- |
| [HTTP Clients](#use-the-key-in-an-http-client) | Send an API key with a request. |
| [Certificates](./common-utilities-certificates.md#read-a-pfx-and-password-from-secrets) | Load a PFX and its password. |
| [Access Tokens](./common-utilities-access-tokens.md) | Authenticate an application with a client secret or [signing certificate](./common-utilities-http-clients.md#connect-the-shipping-client-to-a-signing-certificate). |
| [SMTP](./features-notifications.md#migrate-to-managed-smtp-credentials) | Supply a password with `WithPasswordFromSecret(name)`. |
| [Broadcasting](./features-broadcasting.md#use-a-shared-secret) | Authenticate peers with `SharedSecretFromSecret(name)`. |

## Basic Usage

In a .NET console project, add the Secrets package and the .NET host.

```shell
dotnet add package BridgingIT.DevKit.Common.Secrets
dotnet add package Microsoft.Extensions.Hosting
```

If your host previously used `AddSecrets` through `BridgingIT.DevKit.Common.Utilities`, add the Secrets package and keep your registration and configuration. The [EF Core](#prepare-sql-server-or-azure-sql) and [Azure Key Vault](#azure-key-vault) provider packages already include Secrets as a dependency.

This example reads a disposable API key without a database or vault.

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSecrets(secrets => secrets
    .WithInMemory(new Dictionary<string, string>
    {
        ["shipping-key"] = "development-only"
    }));

using var host = builder.Build();
await host.StartAsync();

var provider = host.Services.GetRequiredService<ISecretProvider>();
var result = await provider.GetAsync("shipping-key");
if (result.IsSuccess)
{
    Console.WriteLine("The shipping API key is available.");
}
else
{
    Console.Error.WriteLine(SecretFailure.Code(result));
}

await host.StopAsync();
```

Change the lookup to a missing name to see `SecretMissing`. If your code needs the value, call `result.Value.Reveal()` only after a successful lookup. Pass the value directly to the consumer and keep it out of logs.

### Use the key in an HTTP client

For an outbound API request, let the [HTTP client](./common-utilities-http-clients.md#send-an-api-key-in-a-header-or-query-parameter) read the key. Add this registration before `builder.Build()` in the example above.

```csharp
builder.Services.AddHttpClient("shipping")
    .Configure(client => client
        .WithBaseAddress("https://shipping.example.com/")
        .WithApiKeyFromSecret("shipping-key")
        .RequireHttps()
        .RequireAuthentication());
```

Inject `IHttpClientFactory` and call `CreateClient("shipping")`. The client sends the key in the `X-Api-Key` header. To change where the key comes from, replace the Secrets registration and keep the client registration.

## Test with in-memory secrets

Choose `WithInMemory()` as the test host's only Secrets provider. It starts empty unless you supply a dictionary of text values or a sequence of `SecretRecord` entries for text and binary data. Build a fresh service provider per test to isolate writes. Scopes within one host share the same store.

This xUnit test simulates a credential change without a database or vault.

```csharp
[Fact]
public async Task GetAsync_AfterRotation_ReturnsReplacement()
{
    var services = new ServiceCollection();
    services.AddSecrets(secrets => secrets
        .WithInMemory(new Dictionary<string, string> { ["shipping-key"] = "test-v1" })
        .AllowSecretOperations());

    await using var host = services.BuildServiceProvider();
    var sut = host.GetRequiredService<ISecretProvider>();
    var writer = host.GetRequiredService<ISecretService>();

    var original = await sut.GetAsync("shipping-key");
    Assert.True(original.IsSuccess);
    Assert.Equal("test-v1", original.Value.Reveal());

    var write = await writer.SetAsync("shipping-key", "test-v2");
    Assert.True(write.IsSuccess);

    var replacement = await sut.GetAsync("shipping-key");
    Assert.True(replacement.IsSuccess);
    Assert.Equal("test-v2", replacement.Value.Reveal());
}
```

Writes are off by default. Use `AllowSecretOperations(false)` to override a test configuration that enables them. Deleting a key removes it immediately. For tests that need version history, recovery, or persistence across restarts, use a managed provider such as [EF Core](#ef-core-startup) with SQLite.

### Test encryption without a database

`WithInMemory()` stores plaintext by default. Add `WithEncryption()` to use the same AES-256-GCM implementation for named secrets and [application strings](#encrypt-a-string-without-creating-a-secret). With no key settings, DevKit generates a random 32-byte key for each service provider.

```csharp
services.AddSecrets(secrets => secrets
    .WithInMemory(memory => memory.WithEncryption())
    .AllowSecretOperations());
```

To supply test data, use `WithInMemory(values, memory => memory.WithEncryption())`. The original dictionary and any values your test reads remain in memory. Use disposable credentials.

Choose the key source for the test you want to run.

| Test | Setup | What survives a new host |
| --- | --- | --- |
| Isolate parallel tests | `memory.WithEncryption()` | Each host gets a fresh key. Neither the named values nor the encrypted strings carry over. |
| Read an encrypted field in a second host | `memory.WithEncryption(true, "current", keys)` | Supply the same key ID and bytes to both hosts. Only application strings you save separately can be decrypted again. |
| Test certificate renewal | `memory.WithEncryptionCertificate("current", "previous")` | The wrapped master key lives in one host. Run the renewal and rewrap steps in that host. |

For the second case, create the key set once in your test fixture and pass it to both registrations.

```csharp
var keys = new Dictionary<string, byte[]>
{
    ["current"] = RandomNumberGenerator.GetBytes(32)
};

services.AddSecrets(secrets => secrets
    .WithInMemory(memory => memory.WithEncryption(true, "current", keys)));
```

`ISecretEncryptionService` works with writes disabled. For key rotation, supply the old and new IDs and select the new ID for encryption. You can also use `memory.WithEncryptionKeyProvider<TestKeys>()` to supply an independent key provider.

For certificate tests, register the named [wrapping certificate](#protect-the-sql-master-key-with-a-certificate) independently of Secrets. After replacing the certificate with a different key pair, keep the old private key registered under the historical name. Call `ISecretService.RewrapEncryptionKeyAsync()` with `AllowSecretOperations()` enabled. A new host cannot recover the old wrapper, even with the same certificate.

To configure a test host through `services.AddSecrets(configuration)`, set `Secrets:Provider` to `InMemory` and `Secrets:Encryption:Enabled` to `true`. Supply [key or certificate settings](#managed-storage-encryption) when the test needs a particular key. Invalid settings block access. Use `memory.WithEncryption(false)` to force plaintext in code.

## Choose a deployment

Select one row for each deployment. A host can switch stores without changing consumers of named secrets. Switching stores does not move data or make existing encrypted application strings portable.

| Situation | Setup | What the host needs |
| --- | --- | --- |
| Unit test or quick local start | [In-memory credentials](#test-with-in-memory-secrets) | Disposable values that can disappear on restart |
| Local or hosted development with persistent data | [SQL with disposable plaintext](#use-disposable-sql-data-in-development) | A development database with the Secrets schema |
| Tests, on-premises SQL Server, or Azure SQL | [SQL with a supplied master key](#supply-a-master-key) | A protected 32-byte key outside the database |
| SQL with certificate-managed key access | [SQL with an RSA certificate](#protect-the-sql-master-key-with-a-certificate) | Access to the certificate's private key on every host |
| Azure production with a managed secret store | [Direct Azure Key Vault](#azure-key-vault) | A vault URI and an identity with secret permissions |

Choose SQL if you need [application string encryption](#encrypt-a-string-without-creating-a-secret), local operation without a cloud service, or control over backup and recovery. You operate the database, private keys, audit trail, and recovery process. Choose direct Key Vault if you want Azure to manage secret storage, version history, and recovery. SQL works independently of Key Vault, including when the application runs in Azure. The Azure adapter provides no SQL master key.

### Switch between SQL and Key Vault

The following host uses SQL Server for local development, hosted development, and tests. Its Azure production deployment reads the same names directly from Key Vault. Reference both provider packages in a host that supports both choices. A SQL-only host can omit the Azure package.

```csharp
var provider = configuration["Secrets:Provider"];
if (provider == "EntityFramework")
{
    var connection = configuration.GetConnectionString("Shipping");
    services.AddDbContext<AppDbContext>(db => db.UseSqlServer(connection));
}

services.AddSecrets(configuration, secrets =>
{
    switch (provider)
    {
        case "EntityFramework":
            secrets.WithEntityFramework<AppDbContext>(ef => ef.WithEncryption(true));
            break;
        case "AzureKeyVault":
            secrets.WithAzureKeyVault();
            break;
    }
});
```

Use the provider names shown above. The SQL branch requires [a master key](#supply-a-master-key) or [a named certificate](#protect-the-sql-master-key-with-a-certificate). For disposable credentials, see [plaintext development setup](#use-disposable-sql-data-in-development).

In Azure production, supply these settings and grant the application's managed identity read access to secrets in the selected vault.

```json
{
  "Secrets": {
    "Provider": "AzureKeyVault",
    "AzureKeyVault": {
      "VaultUri": "https://shipping-prod.vault.azure.net/"
    }
  }
}
```

Provision `shipping-key` in each store before switching. If you also use `shipping-password` and `shipping-pfx`, test both text and binary lookups. A denied vault request returns `SecretDenied`. The host never retries against the development database.

### Prepare SQL Server or Azure SQL

Reference `BridgingIT.DevKit.Infrastructure.EntityFramework` and the EF Core SQL Server provider. Implement `ISecretsContext` on your application's context and expose all three sets. EF Core discovers the mappings automatically.

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options), ISecretsContext
{
    public DbSet<SecretNameEntity> SecretNames => this.Set<SecretNameEntity>();

    public DbSet<SecretVersionEntity> SecretVersions => this.Set<SecretVersionEntity>();

    public DbSet<SecretEncryptionKeyEntity> SecretEncryptionKeys => this.Set<SecretEncryptionKeyEntity>();
}
```

1. From the migrations project, run `dotnet ef migrations add AddSecrets --context AppDbContext`.
2. Check that the migration creates `__Secrets_Names`, `__Secrets_Versions`, and `__Secrets_EncryptionKeys`. Only certificate protection uses the key table.
3. Apply the migration through your deployment process. For a disposable development database, run `dotnet ef database update --context AppDbContext`. DevKit never creates the schema on the first secret request.
4. If the host coordinates startup with `IDatabaseReadyService`, signal `nameof(AppDbContext)` after migration. [Database readiness](#ef-core-startup) also governs key provisioning, string encryption, and seeds.
5. Use encrypted connections with server certificate validation. Capture the connection string before registration, as in the provider switch above. Limit the optional EF configuration import to a separate prefix such as `Shipping--` so it cannot override bootstrap settings. Restrict network access and audit key-table changes outside the database.

For Azure SQL, use the same schema and choose either SQL encryption setup below. If you select Microsoft Entra authentication in a connection string with Microsoft.Data.SqlClient 7 or later, install the matching [Microsoft.Data.SqlClient.Extensions.Azure package](https://learn.microsoft.com/en-us/sql/connect/ado-net/microsoft-data-sql-client-release-notes) in the Azure host. A managed identity with database permissions can use a connection string such as `Server=tcp:shipping.database.windows.net,1433;Database=Shipping;Authentication=Active Directory Managed Identity;Encrypt=True;TrustServerCertificate=False`. Grant that identity access only to the required database and supply the application key independently. See [Microsoft's Azure SQL security guidance](https://learn.microsoft.com/en-us/azure/azure-sql/database/security-best-practice?view=azuresql).

### Use disposable SQL data in development

Use this registration only where disclosure of the entire database and its backups is acceptable. The environment name never changes encryption or enables writes.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(ef => ef
        .WithEncryption(false)
        .WithSeeds(seed => seed.Add("shipping-password", "development-only")))
    .AllowSecretOperations());
```

The seed inserts a missing name after readiness. It preserves an existing value. Remove `AllowSecretOperations()` if the host only needs the seed and reads. To seed from configuration, pass the configuration to `WithEntityFramework` and call [`WithSeeds()`](#development-seeds).

Disabling encryption affects new writes. It leaves stored ciphertext intact. An encrypted version still requires its original key. A missing or incorrect key produces a failure and the caller receives neither plaintext nor ciphertext. With a configured certificate, use the fluent `WithEncryption(false)` override to retain access for historical reads. Selecting a certificate and disabling encryption at the same precedence is a configuration error. Enabling encryption again requires a [migration](#rotate-a-key-or-migrate-plaintext) for any plaintext versions.

### Supply a master key

Use this registration when each host receives the same protected key set through .NET configuration.

```csharp
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef.WithEncryption(true)));
```

Keep the identifier and the requirement in `appsettings.json`.

```json
{
  "Secrets": {
    "Provider": "EntityFramework",
    "Encryption": {
      "Enabled": true,
      "ActiveKeyId": "shipping01"
    }
  }
}
```

For development, open **Secrets** in the [dashboard](./features-presentation-dashboard.md#secrets) and select **Tools → Generate master key**. You need read and management access. This works even before you enable encryption or store writes.

Each time you open the dialog, your browser generates a fresh 32-byte key and displays it as Base64. Select **Copy** to use it in your development configuration. The dashboard clears the key when you close the dialog. It never sends the key to the server, saves it, or changes the active key. The screenshot masks the example key.

[![Generate master key dialog with the development key masked for this guide and the Copy button visible](assets/dashboard/secrets/generate-key.png)](assets/dashboard/secrets/generate-key.png)

For provisioning, you can also generate a key once with [`secrets generate-key`](#use-secrets-from-the-console) or call this helper from a setup tool.

```csharp
var masterKey = SecretEncryption.GenerateMasterKey();
```

The helper returns a Base64 string. Save it before the first write and supply the same value to every replica and after every restart. Generating a new key at startup would make existing data unreadable.

Store the Base64 value under `Secrets:Encryption:Keys:shipping01`. Use a protected configuration file, a mounted file provider, .NET User Secrets for development, or a deployment environment variable named `Secrets__Encryption__Keys__shipping01`. Keep actual values out of source control, process arguments, logs, and configuration dumps. Environment variables can appear in process diagnostics.

If your host already has the key bytes, pass an `IReadOnlyDictionary<string, byte[]>` to `ef.WithEncryption(true, "shipping01", keys)`. To resolve keys yourself, register an `IEncryptionKeyProvider` with `ef.WithEncryptionKeyProvider<ShippingKeys>()`. It must work before Secrets starts.

Keep the identifier stable for the life of a key. Create a new identifier when changing bytes. Replacing the bytes behind an existing ID prevents decryption of earlier values.

### Protect the SQL master key with a certificate

Use a dedicated named RSA certificate with a private key of at least 2,048 bits and support for RSA-OAEP with SHA-256. If the certificate has a Key Usage extension, include Key Encipherment. Grant the service identity access to the private key. Use a protected local file or an operating system certificate store.

```csharp
services.AddCertificates(certificates => certificates
    .Add("secrets-encryption", c => c
        .FromStore("secrets.example.org")
        .RequirePrivateKey()));

services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(ef => ef
        .WithEncryptionCertificate("secrets-encryption")));
```

`FromStore(subject)` selects the newest eligible certificate in the current user's personal store. Use a more precise selector if unrelated certificates share a subject.

For a mounted PFX, pass `configuration` to `AddCertificates` and use `c.FromFile("/run/keys/shipping.pfx").WithPasswordFromConfiguration("Bootstrap:PfxPassword").RequirePrivateKey()`.

Supply the certificate and password before Secrets starts. Loading either from the store it unlocks creates a circular dependency. The built-in Key Vault certificate source is unavailable for this role.

For a configuration-driven deployment, keep the certificate registration, call `ef.WithEncryption(true)` with the host configuration, and supply the following settings.

```json
{
  "Secrets": {
    "Provider": "EntityFramework",
    "Encryption": {
      "Enabled": true,
      "CertificateName": "secrets-encryption"
    }
  }
}
```

Select one source. Omit `ActiveKeyId` and `Keys` in certificate mode. An explicit fluent source replaces the configured source. A later `WithEncryption()` keeps the fluent choice. Conflicting sources at the same precedence produce a configuration error.

#### What SQL stores

The first encryption creates a master key and saves a copy protected by the certificate in `__Secrets_EncryptionKeys`. Keep the private key separate from SQL. You need both the database and that private key to recover the values.

```mermaid
flowchart TD
	subgraph Database["SQL database"]
		Wrapper["__Secrets_EncryptionKeys"]
		Version["__Secrets_Versions"]
	end
	Private["RSA private key<br/>on the host"] --> Unwrap["Unwrap the master key"]
	Wrapper -->|Wrapped master key| Unwrap
	Unwrap --> Derive["Derive the key for this version"]
	Derive --> Open["Authenticate and decrypt"]
	Version -->|Encrypted value| Open
	Open -->|Valid| Value["Return the secret"]
	Open -->|Invalid| Failure["Return a failure"]
```

Set up database permissions before the first encrypted write. If the certificate changes, follow the [renewal and replacement steps](#renew-or-replace-a-wrapping-certificate).

| Identity | Permissions to plan for |
| --- | --- |
| Schema deployment | Apply migrations before the runtime starts. |
| Provisioning | Read the Secrets tables and insert the first key. A first string encryption can provision it without creating a named secret. |
| Runtime | Read the key table and the named data it consumes. Grant separate data-write permissions for seeds, retention, or authorized secret changes as needed. |
| Rotation | Read and update the key row. Enable `AllowSecretOperations()` for this maintenance host. |

The initial insert can occur with `AllowSecretOperations()` off. For a read-only runtime, first use a provisioning identity to encrypt a disposable test string, then decrypt it in a fresh runtime instance. Deny the runtime insert, update, and delete permission on the key table. Never grant routine deletion rights on that table.

Keep credentials out of names and descriptions. These fields remain visible in SQL. Review [OWASP's key storage guidance](https://cheatsheetseries.owasp.org/cheatsheets/Cryptographic_Storage_Cheat_Sheet.html#key-storage) and the [risks and mitigations in Appendix A](#risks-and-mitigations).

## Provider selection

Choose one provider for the host. A fluent selection overrides `Secrets:Provider`. Missing or conflicting selections produce `ConfigurationError` and leave the host running. Switching providers does not copy values. Provision the destination keys before changing the registration.

| Builder method | Scope and supported changes | Default cache lifetime |
| --- | --- | --- |
| `WithConfiguration(section)` | Direct children of an `IConfigurationSection`. Read-only text. | Off |
| `WithEnvironment(prefix)` | Variables with the exact prefix. The remaining name is the key. Read-only text. | Off |
| `WithFiles(directory)` | File names in one directory. Read-only text by default. `binary: true` treats every file as binary. | 1 minute |
| `WithInMemory()` | Optional text or binary seeds and [test encryption](#test-encryption-without-a-database). Supports writes, enable, disable, and immediate deletion. No retained history. | Off |
| `WithFactory(read, probe)` | A scoped asynchronous resolver receives the service provider, name, and cancellation token. It returns `Task<Result<SecretRecord>>`. The health callback is optional. | Off |
| `WithProvider<TStore>()` | A custom `ISecretStore` defines its own capabilities. `WithStore` also accepts a factory and a default cache lifetime. | Off unless configured |
| `WithAzureKeyVault(vaultUri)` | One vault through `Infrastructure.Azure`. Vault permissions and native version and recovery policies apply. | 5 minutes |
| `WithEntityFramework<AppDbContext>()` | Application-owned SQL Server, PostgreSQL, or SQLite database. Supports managed storage operations. | 1 minute |

In the examples, `services` is `builder.Services` and `configuration` is `builder.Configuration`. With `services.AddSecrets(configuration)`, set `Secrets:Provider` to `Configuration`, `Environment`, `Files`, or `InMemory`. Explicit fluent settings override configuration, including `false`.

`Environment` uses `Secrets:Prefix` and `Files` uses `Secrets:Directory`. Both `Configuration` and `InMemory` read direct text entries under `Secrets:Values`. `InMemory` copies them once when the store initializes and starts empty if the section is absent. Writes to that store leave configuration untouched.

Use nonblank names of at most 256 characters. Slashes, backslashes, control characters, `.`, and `..` are invalid. Avoid names that differ only by case. Keep names and descriptions free of credentials because they appear in metadata and diagnostics.

### Azure Key Vault

Reference `BridgingIT.DevKit.Infrastructure.Azure`. Supply the HTTPS vault root as a `Uri` and choose the identity the application uses to read secrets. This provider works independently of the [configuration providers](./features-presentation-configuration.md).

```csharp
services.AddSecrets(secrets => secrets
	.WithAzureKeyVault(vaultUri, identity => identity.WithWorkloadIdentity()));
```

The default identity is system-assigned managed identity. Use `WithManagedIdentity(clientId)` for a user-assigned identity or pass a non-interactive `TokenCredential` to `WithAzureKeyVault`. To read `VaultUri` and identity settings from `Secrets:AzureKeyVault`, use `services.AddSecrets(configuration, secrets => secrets.WithAzureKeyVault())`. The adapter accepts names of up to 127 ASCII letters, digits, or hyphens.

A current value lookup needs no list operation. If Azure denies listing, `SecretPage.IsPartial` can be true even when a direct lookup succeeds. Azure controls soft deletion and recovery. DevKit waits for those operations to complete and offers no vault purge or managed-store re-encryption.

Binary uploads use Base64 with the `file-encoding=base64` tag. The adapter also recognizes `application/x-pkcs12` and `application/octet-stream` as binary. The encoded value must fit within 25 KiB. Unmarked text stays text.

The adapter treats all values as sensitive by default. Set `trustClassificationTags: true` only when all tag writers may authorize disclosure. With that option, an explicit `bdk-is-secret=false` tag identifies non-secret text.

## Values and disclosure

Text reads preserve empty strings and whitespace. An absent key, an expired value, and a type mismatch return different failures. Binary `Reveal()` returns a caller-owned copy. Keep both forms out of logs, exceptions, and diagnostic responses.

Every `SetAsync` defaults to `isSecret: true`. To classify a public identifier as non-secret, submit its value again with `isSecret: false`. This creates a new version on a versioned store. The flag controls display independently of encryption. `GetDisplayValueAsync(name, expectedVersion)` checks the current provider version and rejects stale versions, binary values, and sensitive text.

For a PFX, pass bytes to the binary overload. This example assumes [writes are enabled](#write-permissions-and-concurrency), `secretService` is an injected `ISecretService`, and `pfxBytes` contains the new certificate material.

```csharp
var write = await secretService.SetAsync(
	"shipping-pfx", pfxBytes,
	contentType: "application/x-pkcs12",
	cancellationToken: cancellationToken);

if (write.IsFailure)
{
	Console.Error.WriteLine(SecretFailure.Code(write));
	return;
}

Console.WriteLine($"Stored version {write.Value.Version}.");
```

## Write permissions and concurrency

Writes are off by default. `AllowSecretOperations()` enables supported writes for **every key in the selected provider**, including keys created outside the application. `AllowSecretOperations(false)` explicitly disables them. The equivalent configuration key is `Secrets:AllowSecretOperations`.

The switch applies to management operations in `ISecretService` and dashboard changes. A disabled write returns `SecretDenied`. A read-only adapter still rejects writes with `SecretUnsupported` when the switch is on. The backing store must also permit the operation.

| Operation | Requires the write switch |
| --- | --- |
| `GetInfoAsync`, `ListAsync`, `ListVersionsAsync`, `ListDeletedAsync`, `GetEncryptionSummaryAsync` | No |
| `RefreshAsync`, `InvalidateAsync`, `InvalidateAllAsync` | No |
| `SetAsync`, `DisableAsync`, `EnableAsync`, `DeleteAsync`, `RecoverAsync`, `RestoreVersionAsync`, `ReEncryptAllAsync` | Yes |
| `RewrapEncryptionKeyAsync` on a certificate-protected EF Core or in-memory store | Yes |
| `MigrateToCertificateAsync` on a certificate-protected EF Core store | Yes |
| `ISecretEncryptionService.EncryptAsync` and `DecryptAsync` | No |

Inspect `ISecretService.Capabilities` for provider support. Use `GetInfoAsync` before editing an existing key. Pass its `Revision` as `expectedRevision` when saving. On `SecretConflict`, reload the metadata and review the intervening change. A managed store also checks for changes during the write itself.

The dashboard offers **Create** when the provider supports `ConditionalCreate`. The in-memory and EF Core stores accept an empty `expectedRevision` for an insert that fails if the name already exists. The Key Vault adapter cannot guarantee this condition. To create a vault secret, use the vault or call `SetAsync` from code when creating a new version of an existing name is acceptable.

## Use the Secrets dashboard

Open **Secrets** in the [Dashboard](./features-presentation-dashboard.md#secrets) sidebar. In a web host that already uses the Dashboard, add `WithDashboard()` to your existing Secrets registration to let readers browse metadata. Use `WithReadPolicy(...)` to restrict the page further.

The following example gives signed-in operators access to the management tools. It also enables [store writes](#write-permissions-and-concurrency) so they can replace and recover keys. Omit `AllowSecretOperations()` to keep the store read-only.

```csharp
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("ManageSecrets", policy => policy.RequireRole("SecretOperator"));

builder.Services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(builder.Configuration, ef => ef.WithEncryption(true))
    .AllowSecretOperations()
    .WithDashboard(page => page.WithManagementPolicy("ManageSecrets")));
```

### Find a credential

Start with the provider status. In this example, **Healthy** means the host can reach the EF Core store. The table shows why a particular credential might still fail. `customs-api-key` has expired and `carrier-legacy-key` is disabled.

[![Secrets dashboard showing a healthy EF Core provider, master key encryption and the state, expiry and cache status of each key](assets/dashboard/23-secrets-secrets.png)](assets/dashboard/23-secrets-secrets.png)

1. On **Current**, enter `shipping-` in **Key prefix** and select **Apply**. The list narrows to `shipping-key` and `shipping-region`.
2. Check **State** and **Expires**. **Local cache** and **Last refresh** describe this host. Refreshing the page updates metadata without loading secret values.
3. Select **shipping-key** to inspect its versions. The value stays hidden. Only available text marked **Non-secret** offers **View non-secret text** to a manager.

### Refresh, replace, or recover a key

[![Details for shipping-key with version 2 current, Restore on version 1 and a blank replacement field](assets/dashboard/secrets/versions.png)](assets/dashboard/secrets/versions.png)

| What happened | What to do |
| --- | --- |
| A partner changed the credential in the store | Select **Refresh** to reload it on this host. **Invalidate** clears the local copy so the next read goes back to the provider. |
| You received a new credential | Enter **New text** or upload a binary value. Check the expiry in UTC and select **Replace**. Leave **Classify new text as non-secret** unchecked for credentials. |
| A replacement broke the integration | Under **Version history**, select **Restore** on the last working version. EF Core copies it into a new current version. |
| Someone deleted the key | Open **Deleted**, check **Recover until**, and select **Recover** before that deadline. Check the [recovered key's expiry and enabled state](#version-history-deletion-and-recovery). |

The **Tools** menu beside Refresh is available to managers on both tabs. Select **Invalidate all** and confirm to clear every cached secret on this host, even if a prefix filter is active. The stored values stay unchanged.

[![Secrets Tools menu with Encrypt string, Generate master key and Invalidate all](assets/dashboard/secrets/tools.png)](assets/dashboard/secrets/tools.png)

From the same menu, you can [generate a development master key](#supply-a-master-key) or [encrypt a string with the active key](#encrypt-a-string-from-the-dashboard). Neither action creates a named secret. See [permissions and provider support](./features-presentation-dashboard.md#secrets).

## Use Secrets from the console

Add `.AddConsoleCommands()` to your existing Secrets registration. The extension ships in `BridgingIT.DevKit.Presentation`. You can pass a condition such as `.AddConsoleCommands(builder.Environment.IsDevelopment())`.

This example assumes an authenticated web application with the [Dashboard](./features-presentation-dashboard.md) and an [EF Core store](#prepare-sql-server-or-azure-sql). It enables changes for a trusted development host. Omit `AllowSecretOperations()` for read-only access to the store.

```csharp
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("ManageSecrets", policy => policy.RequireRole("SecretOperator"));

builder.Services.AddConsoleCommandsInteractive();
builder.Services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(builder.Configuration, ef => ef.WithEncryption(true))
    .AllowSecretOperations()
    .AddConsoleCommands()
    .WithDashboard(page => page.WithManagementPolicy("ManageSecrets")));
```

For the local terminal, call `app.UseConsoleCommandsInteractive()` after building the app. In the browser, open [Dashboard → Console](./features-presentation-console-commands.md#dashboard-console) over HTTPS. The browser honors the Secrets page's read policy when configured. Cache changes, key generation, and store changes also require a signed-in user who meets the Secrets management policy. Restrict access to the host terminal separately.

Start with `secrets status` to see which operations your provider supports. Use `help secrets` for the command list.

| Task | Command |
| --- | --- |
| See the provider, write permission, cache settings, and last health check | `secrets status` or `secrets provider` |
| Check the provider now | `secrets health` |
| Count retained plaintext versions and versions encrypted with each key | `secrets encryption` |
| List matching names | `secrets list --prefix shipping- --take 20` |
| Inspect a name or its versions | `secrets info shipping-key` or `secrets versions shipping-key` |
| Create or replace sensitive text | `secrets set shipping-key` |
| Reload a cached value or evict it on this host | `secrets refresh shipping-key` or `secrets invalidate shipping-key` |
| Suspend or resume use | `secrets disable shipping-key` or `secrets enable shipping-key` |
| Delete a name and check the recovery window | `secrets delete shipping-key --confirm` then `secrets list --deleted` |
| Recover a deleted name | `secrets recover shipping-key` |
| Copy a retained version to a new current version | `secrets restore shipping-key 3 --confirm` using the ID from `secrets versions` |

For the next page, repeat the same query with the printed `--after` option. `SecretUnsupported` means the provider lacks that operation. `SecretDenied` can mean the host disabled writes or the browser lacks permission. If the database is still starting, wait for [EF Core readiness](#ef-core-startup) and retry.

**Enter the value only when prompted.** `secrets set` masks input in the terminal and opens a password dialog in the browser. The commands show metadata and never print stored values. For binary values or changes to expiry and other metadata, use the [Secrets service](#write-permissions-and-concurrency).

### Generate a master key

- In the host terminal, run `secrets generate-key /private/shipping.key`. Choose a new file in a protected directory. The command refuses to overwrite an existing file.
- In the browser, run `secrets generate-key` without a path. Save the `secrets-master.key` download in a secure location.

Copy the file contents to the protected [master key setting](#supply-a-master-key). Remove any temporary copies after storing the key securely. Generating a key leaves the running configuration and existing secrets unchanged.

### Clear command history

The terminal and browser share command history on the host. Commands include secret names and any file paths you typed. Prompted values and generated keys stay out of history.

Run `history clear` to remove all entries from memory and delete the saved history file. Run `history clear --keep-last 5` to retain the five most recent commands. Clearing history leaves terminal output, downloaded files, and audit records intact.

## Audit secret reads and writes

Register [DevKit Auditing](./features-application-auditing.md#basic-usage) on the host. Add `WithAuditing()` to your Secrets registration to record reads and writes with any provider.

```csharp
services.AddAuditing();
services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(configuration, ef => ef.WithEncryption(true))
    .WithAuditing()
    .AllowSecretOperations());
```

Omit `AllowSecretOperations()` on readers. Auditing grants no permissions. Use `WithAuditing(reads: false)` to record only changes or `WithAuditing(writes: false)` to record only reads.

| Look for | What it covers |
| --- | --- |
| `SecretRead` | Each value request, including cache hits, explicit refreshes, and attempts to display non-secret text. |
| `SecretWrite` | Each attempted change, including denied writes. Re-encryption, migration, and rewrapping each produce one record for the whole store. Check `MigrationIncomplete` for partial failures. |

The audit record includes the operation (such as `secrets.get`), time, correlation ID, and actor when available. Check `secrets.result` for the outcome. To find the [history of one key](./features-application-auditing.md#standalone-resource-history), use type `Secret` and ID `SecretAudit.ResourceId("shipping-key")`. Records omit values and use a hash of the name. Anyone who can guess a name can compute its ID.

This covers calls through the Secrets API. Reading an imported configuration value or reusing a credential in memory creates no new record. Monitor direct database and vault access separately.

Secret operations still run if auditing is absent, disabled, suppressed, or fails. The default audit store uses bounded memory. For production, configure [durable storage](./features-application-auditing.md#ef-persistence-and-deployment) and [retention](./features-application-auditing.md#retention-readability-and-restore), and monitor delivery failures.

## EF Core startup

[Set up the database context](#prepare-sql-server-or-azure-sql) before registering Secrets. Supply the connection string and encryption keys independently. If your application creates or migrates its database at startup, register that step first.

You can opt into [encryption settings](#managed-storage-encryption), [development seeds](#development-seeds), and [configuration import](#ef-core-configuration-import) independently. Omit `AllowSecretOperations()` for a read-only host.

```csharp
services.AddSecrets(secrets => secrets
	.WithEntityFramework<AppDbContext>(configuration, ef => ef
		.WithEncryption()
		.WithSeeds()
		.WithConfigurationProvider())
	.AllowSecretOperations());
```

If your host uses `IDatabaseReadyService`, signal `nameof(AppDbContext)` after migration. Until that context is ready, Secrets makes no database calls, including for seeds or configuration import. Without the readiness service, Secrets expects the schema to exist.

```mermaid
sequenceDiagram
	participant App as Application
	participant Store as Secrets
	participant Ready as Readiness
	participant DB as SQL database
	Store->>Ready: Wait for AppDbContext
	App->>Store: Read shipping-password
	Store-->>App: SecretsNotReady
	Note over Store,DB: Secrets opens no database connection while waiting
	Ready-->>Store: AppDbContext is ready
	Store->>DB: Check schema and insert missing seeds
	Store->>DB: Read eligible configuration values
	Store->>Store: Publish the snapshot
	App->>Store: Retry the lookup
	Store-->>App: Return the seeded value
```

While waiting, the readiness check reports `Unhealthy`. If a call returns `SecretsNotReady`, retry after database setup and seeding finish. DevKit does not queue writes. Keep credentials needed before startup, such as a required HTTPS certificate, outside this store.

### Development seeds

`WithSeeds()` reads `Secrets:Seeds` once during registration. Each entry has `Key` and `Value`, with optional `ContentType`, `Encoding`, and `IsSecret`. For `shipping-pfx`, supply a Base64 value and `application/x-pkcs12`. Supply `shipping-password` as text. Use protected configuration for both.

For disposable fixtures, the code overload takes the original bytes and text.

```csharp
services.AddSecrets(secrets => secrets
	.WithEntityFramework<AppDbContext>(configuration, ef => ef
		.WithEncryption()
		.WithSeeds(seeds => seeds
			.Add("shipping-pfx", pfxBytes, "application/x-pkcs12")
			.Add("shipping-password", password))));
```

The built-in [startup task](./features-startuptasks.md) can insert missing keys even with writes disabled. This permission covers only the supplied seeds. It grants no write access to custom tasks or dashboard users. Existing keys, including disabled, expired, and soft-deleted keys, keep their history and values. The initializer logs individual failures and continues with the remaining seeds. Configuration reloads never rerun seeding.

## EF Core configuration import

`WithConfiguration(section)` reads settings into Secrets. `WithConfigurationProvider()` goes the other way. It adds a read-only EF source to a mutable configuration manager such as `builder.Configuration`. Passing configuration to `WithEntityFramework` alone publishes nothing.

By default, the import includes **all active text values, including sensitive text**. Anyone who can enumerate configuration can read those strings. For troubleshooting, use `builder.Configuration.GetRedactedDebugView()` to list configuration paths and providers while hiding every value. Keep ordinary configuration dumps out of diagnostics. Use direct lookups when possible. For an options binding, filter the stored names before the database fetches and decrypts payloads.

```csharp
services.AddSecrets(secrets => secrets
	.WithEntityFramework<AppDbContext>(configuration, ef => ef
		.WithEncryption()
		.WithConfigurationProvider(source => source
			.WithPrefix("Shipping--")
			.ReloadEvery(TimeSpan.FromMinutes(5)))));
```

The prefix comparison ignores case and preserves the prefix in the published path. It limits only the import. Each double hyphen becomes `:`. A single hyphen stays intact.

| Stored key | Configuration path without filtering | Included by `Shipping--` |
| --- | --- | --- |
| `Shipping--ApiKey` | `Shipping:ApiKey` | Yes |
| `Shipping--Carriers--0--ApiKey` | `Shipping:Carriers:0:ApiKey` | Yes |
| `Shipping:ClientId` | `Shipping:ClientId` | No |
| `shipping-password` | `shipping-password` | No |
| `shipping-pfx`, binary | None | No |

Empty path segments and ambiguous paths contribute no value. For example, without filtering, `Shipping--ApiKey` and `shipping:apikey` collide. Normal configuration precedence applies. A later source can override EF, and an omitted path can expose an earlier setting. Direct secret reads always stay with the selected provider.

The import keeps a copy of active text values in memory. A failed reload removes the EF values, so an earlier configuration source may become visible again. A failed refresh of one key affects only its path.

Writes through the local Secrets service refresh the affected path. For changes made elsewhere, call `IConfigurationRoot.Reload()` or set `ReloadEvery`. Use `IOptionsMonitor<T>` to observe changes. Assigning a configuration value never writes to the Secrets store.

## List secrets by prefix

Call `ISecretService.ListAsync(new SecretQuery(Prefix: "shipping-"))` to list matching names and metadata without retrieving their values. The default page size is 50. Pass the returned `ContinuationToken` with the same filter to request the next page. Continue until the token is absent. A filtered Key Vault page may be empty and still have a next page.

## Version history, deletion, and recovery

The EF Core provider keeps the latest five versions per name by default, including the current one. `WithVersionLimit(limit)` accepts a minimum of one. A successful replacement prunes the oldest excess versions. A missing, disabled, or expired current version never selects an older value automatically.

| Goal | Action |
| --- | --- |
| Suspend use without losing the value | Call `DisableAsync`. `EnableAsync` restores access only if the value is otherwise usable. |
| Undo a replacement | Find a retained version with `ListVersionsAsync`. Call `RestoreVersionAsync(name, version)` to copy its value and sensitivity into a new current version. |
| Remove a name from use | Call `DeleteAsync`. The name and its retained versions remain reserved for recovery. Expiration alone never starts deletion. |
| Undo deletion | Find the name with `ListDeletedAsync`. Call `RecoverAsync` before `RecoverUntil` in UTC. Recovery preserves versions, expiration, and enabled state. |

You have seven days by default to recover a deleted key. After the deadline, recovery fails and you can reuse the name once automatic cleanup removes it. Cleanup runs every five minutes by default, even with management writes disabled. Use `WithRetention(recoveryPeriod, interval, batchSize, maxBatches)` to change the schedule and limits.

## Managed storage encryption

EF Core supports a supplied master key or a master key protected by a wrapping certificate. `WithEncryption()` binds `Secrets:Encryption` from the supplied configuration. Use `WithEncryption(true)` to require a working key even when configuration is empty. Explicit fluent settings take precedence. Only the [in-memory test provider](#test-encryption-without-a-database) generates a temporary key when encryption is enabled without a key source.

| Managed store settings | Result |
| --- | --- |
| Encryption omitted or only blank key placeholders supplied | Plaintext writes with a warning |
| Encryption explicitly disabled | Plaintext writes with a warning |
| Valid active key or EF wrapping certificate with encryption enabled or implicit | Encrypted writes |
| Encryption explicitly enabled without a usable key | Configuration error |
| Malformed nonempty keys or inconsistent key IDs | Configuration error |

Use disposable credentials in plaintext mode. Retained versions and backups also contain plaintext. An invalid encryption configuration blocks the store, including seeds and maintenance. An encryption failure never falls back to plaintext.

Supply the following settings through a protected source separate from the store.

| Setting | Meaning |
| --- | --- |
| `Secrets:Encryption:Enabled` | Controls encryption for new writes. |
| `Secrets:Encryption:ActiveKeyId` | The key ID for new writes, for example `current`. |
| `Secrets:Encryption:Keys:current` | A Base64 value that decodes to 32 bytes. Add an entry for each historical key ID still needed. |
| `Secrets:Encryption:CertificateName` | Current named RSA certificate for EF Core or in-memory tests. Use this instead of `ActiveKeyId` and `Keys`. |
| `Secrets:Encryption:HistoricalCertificates` | Array of previous names used only for decryption in certificate mode. |

Keep the full type name of your EF Core context stable. Renaming the class or moving it to another namespace can prevent decryption. See [what encryption protects](#what-encryption-protects).

### Rotate a key or migrate plaintext

Changing the active key affects new writes only. Ordinary reads and startup leave existing records untouched. While encryption is active, only the migration operation can read existing plaintext records.

1. Make the new key available on every host that shares the store. Keep earlier keys available for reads.
2. Select the new active ID and enable encrypted writes. Restart hosts that read the key settings at startup.
3. Call `GetEncryptionSummaryAsync` and inspect `Plaintext` and `ByKey`. Counts include historical and recoverable deleted versions.
4. On a host with `AllowSecretOperations()`, call `ReEncryptAllAsync`. Check the result and the per-record report.
5. Restore missing historical keys or resolve conflicting edits, then retry. Check the counts again before retiring an old key. Retain the keys needed for backups.

```csharp
var migration = await secretService.ReEncryptAllAsync(cancellationToken);
if (migration.IsFailure)
{
	Console.Error.WriteLine(SecretFailure.Code(migration));
	return;
}

var report = migration.Value;
Console.WriteLine($"Migrated {report.Migrated}, skipped {report.Skipped}, failed {report.Failed}.");
if (report.Failed > 0)
{
	Console.Error.WriteLine("Review the failed records before retiring any key.");
}
```

`FailedNames` and `FailureReasons` identify records that need attention. The operation skips versions already using the active key. It preserves logical versions and expiration dates. A failed record stays intact, so a retry can continue after a partial migration.

## Encrypt a string without creating a secret

Inject `ISecretEncryptionService` for an application field such as a carrier's private reference. It uses the encryption settings of EF Core or the [in-memory test provider](#test-encryption-without-a-database). The caller authorizes the operation, persists the ciphertext, and manages the field's lifetime. No secret name, version, dashboard registration, or `AllowSecretOperations()` is needed.

```csharp
const string purpose = "shipping.orders.carrier-reference.v1";
var encrypted = await encryption.EncryptAsync(reference, purpose, cancellationToken);
if (encrypted.IsFailure)
{
    Console.Error.WriteLine(SecretFailure.Code(encrypted));
    return;
}

// Save the complete string in the application record.
var stored = encrypted.Value;

// Later, read the field and supply exactly the same purpose.
var decrypted = await encryption.DecryptAsync(stored, purpose, cancellationToken);
if (decrypted.IsFailure)
{
    Console.Error.WriteLine(SecretFailure.Code(decrypted));
    return;
}

var carrierReference = decrypted.Value;
```

- Save the entire encrypted string unchanged. Allow more space than the original text needs. Encrypting the same text twice produces different output.
- Use the same key, store, and purpose to decrypt. Choose a stable, nonblank purpose of at most 256 UTF-8 bytes. Include a record or tenant ID if a value should work only for that record or tenant. Your application still controls access.
- The input can contain empty text, whitespace, and Unicode up to 1 MiB in UTF-8. Keep both plaintext and ciphertext out of diagnostics.
- Wait for EF Core readiness. The first encryption can create the certificate-protected master key. Plaintext mode returns `SecretEncryptionDisabled`. Direct Key Vault returns `SecretUnsupported`.

### Encrypt a string from the dashboard

On the [Secrets page](./features-presentation-dashboard.md#secrets), select **Tools → Encrypt string**. You need read access and the policy configured with `WithManagementPolicy(...)`. You can leave `AllowSecretOperations()` off.

Tap or focus the info icon beside the title to check the provider and encryption mode. The icons beside the fields explain the purpose and input limits.

1. Enter the exact **Purpose** your application passes to `DecryptAsync`, such as `shipping.orders.carrier-reference.v1`.
2. Enter the **Text to encrypt** and select **Encrypt**. The host uses the current provider's active key and clears the text after success.
3. Select **Copy** and save the complete `bdk1.` string in your application record. Closing the dialog clears its fields and result. Keep the purpose available to the application.

[![Encrypt string dialog after a successful operation, with the purpose retained, the input cleared and a copyable encrypted string](assets/dashboard/secrets/encrypt-string.png)](assets/dashboard/secrets/encrypt-string.png)

The dialog creates no named secret. Only application code can decrypt the result. The action is unavailable with plaintext storage or direct Key Vault. When using an in-memory test provider with a generated key, restarting the host makes the result unreadable.

## Renew or replace a wrapping certificate

Check whether the renewed certificate uses the same RSA key pair. A change to the certificate thumbprint alone does not require rewrapping the master key.

```mermaid
flowchart TD
	Match{"Same RSA public key?"}
	Match -->|Yes| Reload["Reload the certificate<br/>Keep the existing key row"]
	Match -->|No| Stage["Pause writes<br/>Stage both private keys"]
	Stage --> Switch["New key as current<br/>Old key as historical"]
	Switch --> Rewrap["RewrapEncryptionKeyAsync"]
	Rewrap -->|Success| Verify["Test with the new key alone"]
	Rewrap -->|Failure| Hold["Keep both keys<br/>Investigate before retrying"]
	Verify -->|Failed| Hold
	Verify -->|Passed| Resume["Resume writes<br/>Keep the old key for backups"]
```

### Renewal with the same RSA key pair

Deploy the renewed certificate and private key, then [reload the named certificate](./common-utilities-certificates.md#rotation-and-recovery) or restart each host. Check the new expiry, read a known secret and decrypt a previously saved string. You can skip `RewrapEncryptionKeyAsync()`.

### Replacement with a new RSA key pair

1. Back up the entire database and confirm that the old private key is recoverable independently. Pause writers, seed tasks, and any background work that creates encrypted values.
2. Stage both private keys on every host. Pin distinct sources so a subject search with `PreferNewestValid` cannot select the replacement for both names. Keep the old certificate under a separate name. An expired certificate can still decrypt through a historical registration.
3. Switch every host to the new current name with the old name in history. Only the maintenance host needs `AllowSecretOperations()` and permission to update the key table.

```csharp
services.AddCertificates(configuration, certificates => certificates
    .Add("shipping-current", c => c.FromFile("/run/keys/current.pfx")
        .WithPasswordFromConfiguration("Bootstrap:CurrentPassword"))
    .Add("shipping-archive", c => c.FromFile("/run/keys/previous.pfx")
        .WithPasswordFromConfiguration("Bootstrap:PreviousPassword")));

services.AddSecrets(secrets => secrets
    .WithEntityFramework<AppDbContext>(ef => ef
        .WithEncryptionCertificate("shipping-current", "shipping-archive"))
    .AllowSecretOperations());
```

The equivalent configuration uses `CertificateName` set to `shipping-current` and `HistoricalCertificates` set to `["shipping-archive"]` under `Secrets:Encryption`. During this interval the historical private key can open the old wrapper for reads. New encryption fails until the wrapper matches the current key. Replacing a file alone can therefore interrupt writes.

Run the following once through the maintenance host's `ISecretService`.

```csharp
var change = await secretService.RewrapEncryptionKeyAsync(cancellationToken);
if (change.IsFailure)
{
    Console.Error.WriteLine(SecretFailure.Code(change));
    return;
}
```

Rewrapping protects the existing master key with the new certificate. Named secrets and application strings stay unchanged. If the operation fails, keep both private keys available while you resolve the error and retry.

Start a fresh process with only the replacement certificate. Read an existing secret, decrypt a saved application string, and verify a new write. Resume traffic, remove the old registration from the live hosts, and retain the old private key separately for older backups. Before the update you can return to the original registration. After the update, returning to the old key requires another rewrap with the new key available for historical reads.

## Move a master key deployment to certificate protection

1. Back up the database, raw keys, and application fields. Record the original EF context identity. Review `GetEncryptionSummaryAsync()`. If a supplied key ID starts with `cert-v1-`, first migrate that key to a different raw ID. Certificate migration reserves this prefix.
2. Pause writers, retention, seed jobs, and configuration import. Register a maintenance host with the new certificate and `AllowSecretOperations()`. Keep the old keys available only to the migration code.
3. For an entirely plaintext store, use [`ReEncryptAllAsync`](#rotate-a-key-or-migrate-plaintext). For any raw-key versions, pass the previous key provider to the explicit migration call.

```csharp
var previousKeys = new DictionaryEncryptionKeyProvider(previousActiveId, previousKeyBytes);
var migration = await secretService.MigrateToCertificateAsync(previousKeys, cancellationToken);
if (migration.IsFailure)
{
    Console.Error.WriteLine(SecretFailure.Code(migration));
    return;
}

var report = migration.Value;
Console.WriteLine($"Migrated {report.Migrated}, skipped {report.Skipped}, failed {report.Failed}.");
```

Migration covers retained versions, including disabled, expired, and recoverable deleted values. A partial failure leaves successful changes in place. Keep all old keys and retry until `Failed` is zero and the summary shows only the new ID. Normal reads never fall back to the old provider.

**Migrate application strings separately.** The summary and migration cover only the managed store. For every application field, decrypt with the old setup and encrypt with the new setup using the original purpose. Compare the saved ciphertext before replacing it to avoid losing a concurrent change. Check actual reads on a fresh instance before reopening the service. This step also applies when retiring raw keys.

### Backup and incident recovery

- Back up all three tables together, even when there are no named secrets. A database with zero names can still protect application strings. Store recoverable private keys or raw key sets separately with restricted access.
- Restore to an isolated database. Use the same EF context's full type name, the matching key set, and the original purposes. Check one named value and a separately saved string. Test this procedure before retiring any key.
- If the key row is lost, stop writes and restore it from a matching backup. A new random key cannot recover old ciphertext. When there are no named versions, an empty table can look like first use. Restrict key creation after provisioning.
- If a master key or private key may have leaked, assume copies of protected data can be read. Rewrapping preserves the master key. Establish fresh keys in a clean store, rotate the underlying credentials, migrate affected fields, and invalidate caches and published configuration on every host.

### Diagnose a failed operation

| Observation | Check first |
| --- | --- |
| `SecretsNotReady` | Wait for the correct database and the initial seed pass. Check migration and readiness logs. |
| `ConfigurationError` | Verify the provider, one winning key source, complete settings, and schema migration. |
| `SecretDenied` | Check `AllowSecretOperations()` for management calls and the database or vault identity's permissions. |
| `SecretEncryptionDisabled` or `SecretUnsupported` | Enable encryption on EF Core or the in-memory provider to use the string service. |
| `CircularDependency` | Move the certificate, its password, or the key provider outside this store. |
| `SecretEncryption` | Verify the key ID, certificate permissions, validity, historical key, wrapper, EF context identity, and purpose. Check for damaged or truncated data. Keep the original ciphertext. |
| **Rewrap required** | Verify both private keys, then complete the controlled replacement above. |

The [Secrets page](./features-presentation-dashboard.md#secrets) shows the encryption mode and whether the master key needs rewrapping. Use [Certificates diagnostics](./common-utilities-certificates.md#rotation-and-recovery) and read a known secret from a fresh host to verify private key access.

## Cache and refresh

Each host has its own cache. Use `WithCache(cache => cache.Enabled().WithLifetime(TimeSpan.FromMinutes(2)))` to change the [provider default](#provider-selection). `WithLimits(maxEntries, maxBytes)` changes the default limits of 1,024 entries and 16 MiB.

A cached value remains available until its lifetime ends or the secret expires, whichever comes first. If access to the underlying key is revoked, the cache may still serve the value. Use `WithCache(cache => cache.Enabled(false))` when every request must check the store.

| Local action | Effect |
| --- | --- |
| `RefreshAsync(name)` | Bypass the cached value and return metadata. A missing, disabled, deleted, or expired result evicts the old value. |
| `InvalidateAsync(name)` | Evict one entry without reading the store. |
| `InvalidateAllAsync()` | Clear the local cache and return the number of evicted entries. |

A local write clears the affected cache entry and notifies local certificate consumers. After rotating a key elsewhere, refresh or invalidate it on every host that needs the change immediately. Cache actions leave imported configuration, issued access tokens, and certificates already in use unchanged. See [configuration reload](#ef-core-configuration-import) and [certificate rotation](./common-utilities-certificates.md#rotation-and-recovery).

## Readiness and diagnostics

The `Secrets` health check reports provider availability. An unavailable store, failed initialization, or timeout returns `Unhealthy`. A provider without a health check returns `Degraded`.

A healthy store can still contain an expired key or deny a read. EF Core checks that the required tables are accessible. Key Vault checks reachability. Neither check proves that the application can read and decrypt a particular value. Check `SecretStatusProvider.GetStatus()` for recent failures and test the required credential with `ISecretProvider`.

When the host supplies `IMetricsService`, [Secrets metrics](./features-metrics.md#secrets) count operations by provider, operation, and outcome. The counter excludes key names and values.

Use the [Secrets dashboard](#use-the-secrets-dashboard) to compare provider health with each key's availability, expiry, and cache status. The page never reveals sensitive stored values or offers binary downloads.

## Appendix A. Security and Compliance

**The EF Core provider can meet a policy requiring encryption of stored secret values.** Require encryption on every writer, migrate existing plaintext, and keep the keys separate from the database and its backups. A stolen backup alone then leaves the values unreadable. A compromised application can still read any secret its identity can access. This assessment covers SQL Server, Azure SQL, PostgreSQL, and SQLite.

**The store is the access boundary.** Give each workload access to a store containing only the credentials it may read. Grant write access separately. [Enable auditing](#audit-secret-reads-and-writes) to trace reads and changes through DevKit, including cache hits and denied writes.

### Assess the deployment

| Configuration | Protection against a database copy | What to verify |
| --- | --- | --- |
| [Plaintext development mode](#use-disposable-sql-data-in-development) | **Fails a requirement for encrypted secret values.** Anyone with table access can read the payloads. | Use disposable credentials only, including in hosted development. The environment name never enables encryption. |
| [Supplied master key](#supply-a-master-key) | **Protected if the key stays separate.** Each version requires the 32-byte key matching its key ID. | Require `WithEncryption(true)`. Exclude keys from source control, deployment images, and database backups. Check who can read the host configuration. |
| [Certificate protection](#protect-the-sql-master-key-with-a-certificate) | **Protected if the private key stays separate.** The backup holds a wrapped master key. The public certificate alone cannot unwrap it. | Configure `WithEncryptionCertificate(...)`. Check private-key permissions and recovery access. A PFX and its password stored alongside the backup defeat this protection. |

Use [direct Azure Key Vault](#azure-key-vault) if you need a separate service to authorize and audit vault requests. Configure [Azure RBAC and audit logging](https://learn.microsoft.com/en-us/azure/key-vault/general/secure-key-vault). A local cache hit makes no vault request. [DevKit Auditing](#audit-secret-reads-and-writes) can record that lookup in the application.

### What encryption protects

In both encrypted modes, DevKit encrypts values before EF Core saves them. It derives keys with [HKDF-SHA-256](https://www.rfc-editor.org/rfc/rfc5869.html) and uses [AES-256-GCM](https://nvlpubs.nist.gov/nistpubs/legacy/sp/nistspecialpublication800-38d.pdf) with a fresh random 96-bit nonce and a 128-bit tag. Certificate mode wraps the master key using [RSA-OAEP with SHA-256](https://www.rfc-editor.org/rfc/rfc8017.html#section-7.1).

DevKit authenticates the envelope header. For named secrets, decryption depends on the store identity, normalized name, version, content type, encoding, and sensitivity. Changing the ciphertext or copying it under another name causes decryption to fail without returning the stored bytes. Disabling encryption allows new plaintext writes and leaves existing ciphertext intact.

Names, descriptions, versions, expiration dates, key IDs, and approximate payload sizes remain visible. DevKit identifies the EF store by the context's full type name. Changing just the database name leaves the encryption context unchanged.

### Risks and mitigations

The table maps selected [NIST SP 800-53 Rev. 5 controls](https://csrc.nist.gov/pubs/sp/800/53/r5/upd1/final) to DevKit behavior and [OWASP Secrets Management guidance](https://cheatsheetseries.owasp.org/cheatsheets/Secrets_Management_Cheat_Sheet.html). Coverage describes what DevKit provides. A compliance decision depends on your policy, the deployed configuration, and evidence that the controls work.

| Control and coverage | Remaining risk | Mitigation and evidence |
| --- | --- | --- |
| Data at rest (SC-28). **Configurable** | Missing settings can permit plaintext writes. Enabling encryption leaves earlier versions and backups unchanged. | Use an encrypted configuration above. [Migrate retained values](#rotate-a-key-or-migrate-plaintext). Save a redacted encryption summary and check backup retention. |
| Key management (SC-12). **Partial** | Anyone with both a backup and the matching key can decrypt the data. Losing the key can make recovery impossible. | [Separate keys from data](https://cheatsheetseries.owasp.org/cheatsheets/Cryptographic_Storage_Cheat_Sheet.html#separation-of-keys-and-data). Record key owners, access grants, rotation dates, and recovery tests. Follow [NIST SP 800-57](https://csrc.nist.gov/pubs/sp/800/57/pt1/r5/final) when setting key lifetimes. |
| Least privilege (AC-6). **Store-wide** | Code with provider access can request any available name. `AllowSecretOperations()` enables management writes across the store. | Isolate workloads with different trust requirements in separate stores with independent identities and keys. Set `AllowSecretOperations(false)` on readers. Test denied writes and [dashboard policies](#readiness-and-diagnostics). |
| Separation of duties (AC-5). **Deployment responsibility** | A database writer can restore old records, change enabled flags or expiration, or replace a wrapper using the public key. The authentication tag cannot detect a complete rollback. | Separate [deployment, provisioning, runtime, and rotation roles](#what-sql-stores). Deny runtime writes to `__Secrets_EncryptionKeys` after provisioning. Review grants for seeds and retention separately. Audit restores and direct database changes. |
| Audit events and attribution (AU-2, AU-3). **Configurable** | Database logs miss cache hits. A host may lack an authenticated actor. Suppression, capture limits, or delivery failures can leave gaps. | [Select reads and writes](#audit-secret-reads-and-writes), configure actor attribution and durable storage, and monitor capture failures. Verify the stored identity, resource ID, operation, time, correlation, and outcome. |
| Audit protection (AU-9). **Deployment responsibility** | Operators who can edit local logs can hide changes. Logs or dumps can expose credentials. | Send [redacted events](https://cheatsheetseries.owasp.org/cheatsheets/Logging_Cheat_Sheet.html#data-to-exclude) to a separately administered destination. Verify access restrictions, retention, and alerts for key changes. |
| Backup and recovery (CP-9, CP-10). **Deployment responsibility** | A healthy database may contain secrets the host can no longer decrypt. An older backup may require a retired private key. | Back up all three tables together. Test [isolated recovery](#backup-and-incident-recovery) with the matching keys. Record the elapsed time and compare it with your recovery objective. |

**Limit plaintext exposure after a read.** Keep `isSecret: true` for credentials. [Non-secret text](#values-and-disclosure) can appear on the dashboard. [Configuration import](#ef-core-configuration-import) includes sensitive text by default. Prefer direct lookups, filter imports, shorten or disable [caching](#cache-and-refresh), restrict memory dumps, and leave [EF Core sensitive data logging](https://learn.microsoft.com/en-us/ef/core/logging-events-diagnostics/simple-logging#sensitive-data) off.

### Protect the database connection and files

Apply [OWASP's database security guidance](https://cheatsheetseries.owasp.org/cheatsheets/Database_Security_Cheat_Sheet.html) to the database and its administration tools. Configure transport protection (SC-8) for remote connections. Retain the redacted client settings and a test showing that the client rejects an untrusted server certificate.

| Database | Recommended controls |
| --- | --- |
| SQL Server and Azure SQL | Set [`Encrypt=True` and `TrustServerCertificate=False`](https://learn.microsoft.com/en-us/sql/connect/ado-net/encryption-and-certificate-validation) to validate the server name and trust chain. [Transparent data encryption](https://learn.microsoft.com/en-us/sql/relational-databases/security/encryption/transparent-data-encryption) protects files at rest. An authorized query still returns table contents, so keep application encryption enabled. |
| PostgreSQL | Use [`SSL Mode=VerifyFull`](https://www.npgsql.org/doc/security.html) with the expected host name and a trusted root certificate. |
| SQLite | Restrict access to the database directory, including journals, [write-ahead logs and shared-memory files](https://www.sqlite.org/wal.html). SQLite uses [file permissions](https://www.sqlite.org/omitted.html). If the runtime must write secret versions while database permissions prevent it from modifying the key table, choose SQL Server or PostgreSQL. |

### Review additional requirements when they apply

- If the system processes personal data subject to [GDPR Article 32](https://eur-lex.europa.eu/eli/reg/2016/679/2016-05-04/eng/pdf#page=28), document the risks to individuals and the measures you chose. Include evidence of access restrictions, resilience, timely recovery, and regular testing alongside encryption.
- If policy requires FIPS 140 validation, verify the deployed cryptographic module, version, operating environment, and approved mode against its [NIST validation certificate and security policy](https://csrc.nist.gov/projects/cryptographic-module-validation-program/validated-modules). Selecting AES-GCM or certificate mode alone establishes no such validation.

### Verify the deployment and rehearse recovery

Use these checks as a starting point for a [control assessment](https://csrc.nist.gov/pubs/sp/800/53/a/r5/final). Record the environment, build, reviewer, date, and outcome. For each gap, document the remaining risk, owner, mitigation, and retest date. Keep secret values and key material out of the evidence.

1. Call `GetEncryptionSummaryAsync()`. Confirm `Enabled` is true, `Plaintext` is zero, and `ByKey` contains only expected IDs. The summary counts retained named versions by key ID. It neither tests decryption nor counts [application strings](#encrypt-a-string-without-creating-a-secret).
2. Restore to an isolated environment. In a fresh process, read a known test secret and decrypt a saved application string with its original purpose. Repeat without the matching key in another fresh process. Both operations must fail. Provider health alone cannot prove decryption works.
3. Test the runtime and maintenance identities separately. Verify that a reader cannot change a secret or the key table. With caching and auditing enabled, read one test key twice, attempt a denied write, then change it as a manager. Confirm both reads and both write outcomes in the audit store. Check that the old and new values are absent from the stored documents.
4. Rehearse a key compromise (IR-4). Assume copied values are exposed. Revoke affected credentials at their issuers, provision fresh keys in a clean store, migrate application fields, and refresh every host's cache and configuration. [Rewrapping](#replacement-with-a-new-rsa-key-pair) preserves the same master key and cannot undo a compromise.

## Disclaimer for local development

DevKit Secrets does not replace [.NET Secret Manager (`dotnet user-secrets`)](https://learn.microsoft.com/en-us/aspnet/core/security/app-secrets?view=aspnetcore-11.0&tabs=windows%2Cpowershell). For example, use Secret Manager to keep your local database connection string out of source control. Your app can then use DevKit Secrets to read API keys from the EF Core store.

Secret Manager stores values without encryption. Use it only for development.
