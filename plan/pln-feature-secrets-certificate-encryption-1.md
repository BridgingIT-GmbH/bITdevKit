---
goal: 'Support SQL Server and Azure Key Vault through Secrets with certificate protection and on-demand string encryption'
version: '1.0'
date_created: '2026-12-14'
last_updated: '2026-12-14'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: ['feature', 'common-utilities', 'secrets', 'certificates', 'encryption']
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-brightgreen)

The goal is a secure, application-managed alternative to Azure Key Vault for organizations that run SQL Server on premises or use Azure SQL. Hosting location never selects a provider or relaxes encryption. Keep the existing direct Key Vault provider for organizations that want Azure to manage the secrets themselves.

The reference deployment uses SQL Server for local development, hosted development and tests. Azure production uses Key Vault directly. The host changes the provider at startup. Application code keeps using `ISecretProvider` for named reads and `ISecretService` for supported management operations. Other providers remain available. This plan adds provider-specific work only for SQL and Key Vault.

With SQL selected, a shipping application encrypts a tracking reference before it saves an order. Another instance can decrypt that reference after a restart. Neither call creates a named secret. Both instances use the encryption settings they already share with Secrets.

Keep the existing master key option. Add a certificate option for deployments that supply an RSA private key through the named Certificates feature. DevKit generates a random master key, encrypts it with the certificate's public key and stores the encrypted key alongside the managed store. This operation is called wrapping. The matching private key is required to unwrap the master key. Certificate renewal can then leave both the secret records and the tracking references intact.

This plan extends the [completed integrations plan](pln-feature-common-utilities-integrations-1.md). This plan supersedes the earlier requirement to obtain SQL encryption keys from Key Vault. See the [Secrets setup guide](../docs/common-secrets.md#choose-a-deployment) for deployment examples and operating procedures.

## 1. Requirements & Constraints

### Change providers without changing consumers

Select one Secrets provider in the host at startup. Register `AppDbContext` and its database readiness service only in the SQL deployment. For the vault deployment, supply the vault URI and a managed identity.

```csharp
services.AddSecrets(configuration, secrets =>
{
	switch (configuration["Secrets:Provider"])
	{
		case "EntityFramework":
			secrets.WithEntityFramework<AppDbContext>(ef => ef.WithEncryption());
			break;
		case "AzureKeyVault":
			secrets.WithAzureKeyVault();
			break;
	}
});
```

Set `Secrets:Provider` to `EntityFramework` and supply `Secrets:Encryption` independently for each SQL environment. For production set it to `AzureKeyVault` and supply `Secrets:AzureKeyVault:VaultUri`. Keep the logical secret names identical and provision different values and encryption keys per environment. Changing the provider neither copies data nor grants access to another environment's ciphertext. A vault failure must never select SQL.

### Deployment choices

| Deployment | Secrets provider | Encryption |
| --- | --- | --- |
| Local development, hosted development and tests | SQL Server via EF Core | Use disposable plaintext or an independent master key or certificate. Enable encryption in tests that exercise the string service. |
| On-premises production | SQL Server via EF Core | Require a protected master key or a named RSA certificate supplied outside SQL. |
| Azure-hosted production with SQL | Azure SQL via EF Core | Use the same independent master key or certificate options. No vault client, vault permissions or vault availability dependency. |
| Azure-hosted production with Key Vault | Direct `WithAzureKeyVault()` | Key Vault stores and protects each named secret. The host needs neither a Secrets database nor an application master key. |

The provider switch covers named secrets. On-demand string encryption requires the managed store's encryption setup. Direct Key Vault storage exposes no application encryption key. Return `SecretUnsupported` for the two string methods in that deployment. Never send an arbitrary string to the vault as a temporary secret. A workload that needs these methods in Azure can select Azure SQL.

For either SQL deployment, separate the runtime identity from schema migration and key administration. Require authenticated, certificate-validated SQL connections, restricted network access, protected backups, separate recovery of key material and an audit destination outside the application database. Keep dashboard management and bulk configuration import off unless the host explicitly needs them. On Azure, scope the managed identity to the selected backend. Use the same application APIs in both environments.

### Developer contract

Choose one encryption source for SQL. Keep the existing registration for a master key supplied through protected configuration.

```csharp
services.AddSecrets(secrets => secrets
	.WithEntityFramework<AppDbContext>(configuration, ef => ef
		.WithEncryption(true)));
```

For SQL certificate protection, register the certificate independently of this store.

```csharp
services.AddCertificates(certificates => certificates
	.Add("secrets-encryption", c => c
		.FromStore("secrets.example.org")
		.RequirePrivateKey()));

services.AddSecrets(secrets => secrets
	.WithEntityFramework<AppDbContext>(ef => ef
		.WithEncryptionCertificate("secrets-encryption")));
```

Inject `ISecretEncryptionService` with either SQL setup. The caller owns the returned ciphertext. Use a stable purpose for each field so a value encrypted for one use fails authentication in another.

```csharp
public sealed class ShippingReferences(ISecretEncryptionService encryption)
{
	private const string Purpose = "shipping.orders.tracking-reference.v1";

	public Task<Result<string>> EncryptAsync(string reference, CancellationToken ct) =>
		encryption.EncryptAsync(reference, Purpose, ct);

	public Task<Result<string>> DecryptAsync(string ciphertext, CancellationToken ct) =>
		encryption.DecryptAsync(ciphertext, Purpose, ct);
}
```

| ID | Contract | Verification |
| --- | --- | --- |
| REQ-001 | Keep configured keys, explicit key dictionaries and `WithEncryptionKeyProvider<T>()` compatible. Target certificate protection on SQL Server and Azure SQL through EF Core. Preserve existing behavior on other providers. Preserve plaintext development in local and hosted environments. | TEST-001, TEST-004 |
| REQ-002 | Register the string service once through `AddSecrets`. For SQL, reuse the active and historical keys without a second setup. Direct Key Vault preserves native secret storage without exposing a master key. String calls require no named secret write, seed, dashboard or `AllowSecretOperations()`. | TEST-002, TEST-005 |
| REQ-003 | Share one durable wrapped master key per certificate-protected store across processes. Allow first use for a string alone. An existing store with a provisioned key must work with a database identity that has read access to that key. | TEST-003, TEST-004 |
| REQ-004 | Separate certificate renewal, changing the AES master key, and migrating existing values. Rotate the wrapping certificate in constant work with respect to the number of secrets. | TEST-006, TEST-007, TEST-009 |
| REQ-005 | Report provider state, certificate dependency and safe outcomes through the existing diagnostics. Keep individual secret failures out of global health. | TEST-008 |
| REQ-006 | Keep SQL Server and Azure SQL independent of Key Vault. Preserve the direct Key Vault Secrets provider as an alternative. Never fetch SQL master keys from Key Vault. | TEST-010, TEST-011 |
| REQ-007 | Run the same named-secret consumer against development, hosted development, test and production by changing host settings. Preserve provider-specific capabilities and prevent cross-environment fallback. | TEST-012 |

### Behavior by configuration

| Selected settings | Managed secret values | Application strings |
| --- | --- | --- |
| Existing master key or external key provider | Keep the current keyed format and historical reads. | Encrypt with the active key. Resolve the recorded key ID for decryption. |
| Named certificate | Require the wrapped master key and the matching private key. | Use the same wrapped master key and a separate purpose. |
| Encryption omitted, explicitly disabled, or optional with empty settings | Warn and permit plaintext writes. Keep encrypted versions intact. Read them only when their original key remains available. | Both methods fail with `SecretEncryptionDisabled`. Never return the input as a successful encryption. |
| Required settings missing, conflicting or malformed | Reject the affected registration with `ConfigurationError`. | Return the same failure. |
| Unavailable key, wrong certificate, corrupt envelope or authentication failure | Return `SecretEncryption` without changing the saved value. | Return `SecretEncryption` without a value. |
| Direct Key Vault or another source without managed encryption | Preserve its existing semantics. | Return `SecretUnsupported`. |

- **SEC-001** Preserve the existing HKDF-SHA256 derivation and AES-256-GCM envelope. Use .NET RSA-OAEP with SHA-256 for wrapping only. Never derive key bytes from a certificate, thumbprint or password. Never export the RSA private key.
- **SEC-002** Separate application and stored-secret purposes before key derivation. A caller controls only the application purpose suffix. Never expose a raw key, a key resolver, or arbitrary certificate selection through the string service.
- **SEC-003** Resolve a named certificate independently of Secrets. Reject a certificate or password sourced from the protected store. Detect indirect cycles before waiting on a shared load. Keep database credentials and certificate bootstrap settings outside EF configuration import.
- **SEC-004** Treat plaintext, ciphertext, wrapped keys, private material and caller purposes as sensitive. Exclude them from logs, errors, traces, metric labels, audit events and dashboards. Clear owned temporary byte buffers. Managed strings and values already returned to a caller cannot be erased by the service.
- **CON-001** Honor `IDatabaseReadyService` before any EF access, including key metadata, bootstrap, maintenance and retries. Return `SecretsNotReady` before the gate opens. Preserve the exclusive seed pass. Keep the host running on configuration and provider failures.
- **CON-002** Use `Task<Result<T>>` or `Task<Result>` for public operations. Propagate caller cancellation. Use the existing BCL, DI, logging, metrics and certificate leases. Keep database and Azure dependencies out of `Common.Secrets` and `Common.Utilities`.
- **GUD-001** Follow `AGENTS.md`, `.github/copilot-instructions.md` and `.editorconfig`. Document public APIs with XML examples. Use generated test keys and disposable databases.
- **PAT-001** Keep one Secrets provider per host. Preserve fluent precedence. Let the host select the provider from configuration. The library must never infer a provider from the environment name.

## 2. Implementation Steps

Paths in tasks are repository-relative. A filename following a directory in the same task belongs to that directory. Execute tasks within each phase in listed order unless marked independent. Each phase ends when its listed tests pass.

### Implementation Phase 1

- **GOAL-001** Deliver on-demand string encryption for existing master key deployments first.
- Use the existing Secrets registration and keyed helper. Verify with TEST-001 and TEST-002.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-001 | In `src/Common.Secrets/ISecretEncryptionService.cs`, declare `EncryptAsync(string plaintext, string purpose, CancellationToken cancellationToken = default)` and `DecryptAsync(string ciphertext, string purpose, CancellationToken cancellationToken = default)`. Both return `Task<Result<string>>`. Accept an empty plaintext. Reject null plaintext, null ciphertext, invalid UTF-16 and a missing or whitespace-only purpose with `SecretInvalidValue`. Add `SecretEncryptionDisabled` to `SecretFailure.Code` in `ISecretStore.cs`. | ✅ | 2026-12-14 |
| TASK-002 | In `src/Common.Secrets/Storage/SecretEncryption.cs`, share the existing key resolution with string operations through private implementation code. Preserve `Purpose(SecretInfo)`, the `secrets:v1:` domain and every existing byte of the storage format. Use the keyed string overloads in `src/Common.Utilities/Security/EncryptionHelper.Keyed.cs`. | ✅ | 2026-12-14 |
| TASK-003 | Implement `src/Common.Secrets/SecretEncryptionService.cs`. Encode strict UTF-8. Limit the purpose to 256 UTF-8 bytes and the plaintext to 1 MiB. Enforce the decoded bound and cap encoded input at the corresponding Base64 length including maximum keyed header, GCM overhead and prefix before decoding. Return `SecretTooLarge` on overflow. Use `secrets-app:v1:` followed by Base64 of the store identity and exact purpose, each written with `BinaryWriter.Write(string)`. Return `bdk1.` plus the helper's Base64 envelope. Require the exact prefix on input. Reject unknown versions, malformed values and authentication failures without trying another decoder. | ✅ | 2026-12-14 |
| TASK-004 | In `src/Common.Secrets/ServiceCollectionExtensions.cs`, register the singleton with `TryAddSingleton`. Route through `SecretRuntime.RunAsync`. Obtain the key context only through the selected `ManagedSecretStore.Encryption`. Return `SecretUnsupported` for direct Key Vault without contacting Azure. Bypass the named-secret cache and write permission check. Never call `SetAsync`, create a logical version or publish a configuration change. | ✅ | 2026-12-14 |
| TASK-005 | In `tests/Common.UnitTests/Secrets/SecretEncryptionServiceTests.cs`, cover the public string contract. Include a pre-change keyed payload fixture generated from disposable material. Verify historical compatibility and purpose separation in both directions. | ✅ | 2026-12-14 |

### Implementation Phase 2

- **GOAL-002** Define the certificate option and the protected master key format.
- Requires Phase 1. Verify with TEST-001 and TEST-003.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-006 | Add `WithEncryptionCertificate(string name, params string[] historicalNames)` to `EntityFrameworkSecretsBuilder` in `src/Infrastructure.EntityFramework/Secrets/SecretsBuilderExtensions.cs`. Store the selected name and history in `src/Common.Secrets/Storage/ManagedSecretsBuilder.cs`. Bind `Secrets:Encryption:CertificateName` and `HistoricalCertificates` through EF Core’s `WithEncryption()`. Fail closed on certificate settings with a managed adapter that lacks key storage. A fluent source replaces the configured source as a unit. Reject multiple distinct fluent sources or ambiguous configuration at the winning level. A bare `WithEncryption()` never resets a fluent choice. | ✅ | 2026-12-14 |
| TASK-007 | In `src/Common.Secrets/SecretsBuilder.cs`, finalize the selection in `WithManagedStore` before certificate registrations freeze. A named option requires encryption. Explicit `WithEncryption(false)` disables new encrypted writes when selected instead. Reject blank certificate names, history without a current name and conflicting enablement at the same precedence. Register `CertificateRequirement` for current encryption and decryption and for historical decryption only. Handle either DI registration order. | ✅ | 2026-12-14 |
| TASK-008 | In `src/Common.Utilities/Certificates/CertificatesBuilder.cs`, validate the final source and password references for the Secrets encryption consumer during `Freeze`. Use `src/Common.Utilities/Integrations/LookupChain.cs` around key resolution and string calls. Reject cycles with `CircularDependency` before reacquiring the same in-flight resource. Reject the built-in `AzureKeyVault` certificate source for SQL key protection before requesting a lease. Preserve unrelated certificate sources and token adapters. | ✅ | 2026-12-14 |
| TASK-009 | Create `src/Common.Secrets/Storage/SecretKeyEnvelope.cs` and `ISecretKeyRepository.cs`. Model a single slot with format version 1, random immutable key ID, wrapping public key fingerprint, wrapped bytes and concurrency revision. Specify `ReadKeyAsync`, `TryCreateKeyAsync` and `TryReplaceKeyAsync` with cancellation and typed results. Use an optional adapter interface to keep existing custom repositories compatible. | ✅ | 2026-12-14 |
| TASK-010 | Implement `Wrap` and `Unwrap` in `src/Common.Secrets/Storage/CertificateKeyWrapper.cs`. Use an RSA key of at least 2048 bits and require KeyEncipherment when the Key Usage extension exists. Compute the fingerprint with SHA-256 over the DER SubjectPublicKeyInfo. Wrap a 32-byte random master key and the 32-byte SHA-256 digest of the context with `RSAEncryptionPadding.OaepSHA256`. Encode format domain `bdk.secrets.wrap.v1`, store identity, key ID and fingerprint as length-prefixed UTF-8 strings. Verify size and digest before accepting the key. | ✅ | 2026-12-14 |
| TASK-011 | In `tests/Common.UnitTests/Secrets/CertificateKeyWrapperTests.cs`, exercise the format, key checks, dependency rules and registration matrix. Require successful unwrap and a fixed-time comparison with the candidate key before any create or rewrap can commit. | ✅ | 2026-12-14 |

### Implementation Phase 3

- **GOAL-003** Persist one wrapped SQL key across restarts and keep SQL independent of the direct Key Vault provider.
- Requires Phase 2. TASK-013 is independent and can start immediately. Verify with TEST-004, TEST-005 and the controlled Key Vault cases in TEST-011.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-012 | Add `SecretEncryptionKeyEntity.cs` and `EntityFrameworkSecretsProvider.Keys.cs` in `src/Infrastructure.EntityFramework/Secrets/`. Require `ISecretsContext.SecretEncryptionKeys` and map `__Secrets_EncryptionKeys` through the entity's `[EntityTypeConfiguration]` with integer primary key 1, format integer, 40-character key ID (`cert-v1-` plus a GUID in N format) and 32-character GUID revision in N format, 64-character uppercase hex fingerprint and binary wrapped bytes. Implement the repository using `InScopeAsync`, the existing transactions, a unique insert and a conditional update by revision. Supply migration instructions for host-owned contexts. Plaintext and supplied master key modes must issue no queries against this table. | ✅ | 2026-12-14 |
| TASK-013 | Remove the unshipped `src/Infrastructure.Azure/Identity/AzureKeyVaultEncryptionKeyProvider.cs` and the two bootstrap-key tests plus unused `StoreSettings` helper in `tests/Infrastructure.UnitTests/Azure/IntegrationSourceTests.cs`. Replace them with direct vault isolation checks. Remove the vault bootstrap option from the encryption section of `docs/specs/spec-common-utilities-secrets.md`. Preserve `WithAzureKeyVault()`, `AzureKeyVaultSecretsProvider`, general-purpose `IEncryptionKeyProvider` extension points and independent Azure certificate and identity features. | ✅ | 2026-12-14 |
| TASK-014 | Add `src/Common.Secrets/Storage/CertificateEncryptionKeyProvider.cs`. Resolve leases lazily through `ICertificateProvider.GetAsync` and `ICertificateBindingProvider.GetForDecryptionAsync`. Require access to the private key for both first use and unlock. Generate 32 bytes with `RandomNumberGenerator.GetBytes` and the prefixed key ID only on first encryption in an empty store. Commit the verified wrapper before returning ciphertext. A losing initializer discards its candidate, reads the winner and unwraps it. Never replace an unreadable record. | ✅ | 2026-12-14 |
| TASK-015 | In `src/Common.Secrets/Storage/SecretEncryption.cs` and `SecretsBuilder.WithManagedStore`, share the certificate key provider between records and strings. Keep it private to the selected store. Reuse the current keyed helper and `IEncryptionKeyProvider` contract behind the existing Result boundary. Check the persisted key ID on decryption. Keep the key ID stable through every rewrap. Include that ID in string and record envelopes. Keep raw key configuration out of certificate mode. | ✅ | 2026-12-14 |
| TASK-016 | In `src/Infrastructure.EntityFramework/Secrets/SecretsConfigurationRefresh.cs`, bind bootstrap operations to `repository.ForInitialization()` during seeding. Use the ordinary gated repository after initialization. Recheck readiness before opening a context or issuing a command. Handle a missing key table as a migration error. Never run schema creation in a request. Apply the same encryption to seeds, configuration import, restores and dashboard writes. | ✅ | 2026-12-14 |
| TASK-017 | Add `tests/Infrastructure.IntegrationTests/Secrets/CertificateKeyRepositoryTests.cs` and `CertificateEncryptionTests.cs` with `SecretDatabaseFixture`. Extend `tests/Infrastructure.IntegrationTests/EntityFramework/Secrets/DatabaseGateTests.cs`. Verify concurrency, seed access, missing schema, initialization failure and recovery across restarts. Verify both SQL encryption options without registering any Azure services. | ✅ | 2026-12-14 |

First encryption can provision one technical key record even when secret management is disabled. A database identity without insert rights must use a key provisioned by a deployment identity. Return `SecretDenied` on permission failure. Reads, decryptions, probes, registration and dashboard rendering never provision keys. If any retained versions exist without a wrapper, require explicit migration or recovery. Never generate a replacement on a failed lookup.

### Implementation Phase 4

- **GOAL-004** Use the same setup for application strings, rotation and controlled migration.
- Requires Phase 3. Verify with TEST-005 through TEST-007.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-018 | In `src/Common.Secrets/Storage/CertificateEncryptionKeyProvider.cs`, coalesce simultaneous unwraps. Reuse an unwrapped key only for a matching wrapper revision, certificate generation and fingerprint. Check the current wrapper on each independent key acquisition. Evict on binding change, unusable certificate, readiness loss, revision change or disposal. Scope owned buffers to active callers, dispose leases and wipe owned keys after the last user. Avoid synchronous waits and shared cancellation by one caller. | ✅ | 2026-12-14 |
| TASK-019 | In `src/Common.Secrets/ISecretService.cs` and `SecretService.cs`, add `Task<Result> RewrapEncryptionKeyAsync(CancellationToken cancellationToken = default)`. Use a default unsupported implementation for external implementers. Require `AllowSecretOperations()` and a managed certificate store. Reuse the existing write checks and audit path. Never expose a raw key to the caller. | ✅ | 2026-12-14 |
| TASK-020 | Implement the rewrap operation in `src/Common.Secrets/Storage/CertificateEncryptionKeyProvider.cs` for the selected managed store. Unwrap using the recorded fingerprint and explicitly registered history. Verify a new wrapper with the current private key. Replace only the key record using the expected revision. Preserve key ID and master key bytes. Same public key is a verified no-op. On conflict reread once, accept an equivalent winner or return `SecretConflict`. | ✅ | 2026-12-14 |
| TASK-021 | Add `MigrateToCertificateAsync(IEncryptionKeyProvider previousKeys, CancellationToken cancellationToken = default)` returning `Task<Result<SecretMigrationReport>>` on the same management service. Restrict this operation to an authorized maintenance host. Use a fresh certificate-protected key and reuse the batched `ReEncryptAllAsync` loop and conditional `ReplacePayloadAsync` in `ManagedSecretStore.cs`. Resolve previous keys only inside this call. Accept plaintext through the existing explicit migration path. Keep application reads and writes free of fallback providers. | ✅ | 2026-12-14 |
| TASK-022 | Extend `tests/Infrastructure.IntegrationTests/Secrets/CertificateEncryptionTests.cs` for two hosts, string-only first use and certificate renewal. Add `CertificateMigrationTests.cs` beside it for partial migration, historical versions, stale updates, interrupted rewrap, restore and recovery. Verify application strings across each transition separately from managed records. | ✅ | 2026-12-14 |

### Rotation and migration rules

| Event | Required behavior |
| --- | --- |
| Renew with the same RSA public key | Revalidate the lease. Keep the existing wrapped key and all payloads. |
| Replace the RSA key pair | Register the previous key under a separate name, for example `WithEncryptionCertificate("current", "archive")`. Grant historical decryption only. Stage both keys on all hosts before switching. While only history matches the wrapper, allow decryptions and block new encryptions pending explicit rewrap. Resume writes after rewrap. |
| Switch an existing master key deployment to certificate mode | Back up the database and keys. Pause writers, seeds and automatic configuration import. Use a maintenance host with the new certificate and pass the old provider only to migration. Preflight every old key ID before first provisioning. Reserve the `cert-v1-` prefix for newly generated IDs during migration. Reject migration on a legacy ID collision and document moving those values to another legacy ID first. Do not restrict existing raw key deployments. Migrate retained and recoverable versions, retry conflicts, and verify counts plus actual reads on a fresh host. Never treat a missing wrapper for an existing certificate key as an invitation to start over. |
| Migrate plaintext only | Permit the authorized `ReEncryptAllAsync` path to provision the first wrapper after confirming all retained versions are plaintext. Ordinary reads remain blocked until migration succeeds. |
| Rotate raw master keys or change encryption source for application strings | Preserve the old keys. The application locates its own ciphertext, decrypts with the old setup and encrypts with the new setup using the same purpose. Compare the saved ciphertext before replacement. The Secrets migration and its counts cover only managed records. |
| Restore a backup | Restore the wrapped key and secret tables together. Retain the matching private key for each required backup. Verify at least one independently saved string. Never delete or regenerate the wrapper when the last named secret expires. |

### Implementation Phase 5

- **GOAL-005** Make failures diagnosable and verify both options without exposing values.
- Requires Phase 4. TASK-023 and TASK-024 can run independently. Verify with TEST-008 through TEST-012.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-023 | In `src/Common.Secrets/SecretTelemetry.cs`, reuse the existing counter and duration instruments with fixed operations `encrypt-string`, `decrypt-string`, `wrap`, `unwrap` and `rewrap`. Audit provisioning, migration and rewrap. Track the selected mode and last safe outcome in `SecretStatusProvider.cs`. Preserve provider-only health probes. Reuse certificate expiry and load diagnostics. | ✅ | 2026-12-14 |
| TASK-024 | Use the existing `SecretsView.Status` in `src/Presentation.Web/Secrets/Dashboard/Pages/Content.cshtml` to show plaintext, master key or certificate mode, the configured certificate name and rewrap status. Respect existing authorization. Keep refreshes passive. Allow managers to encrypt a string through the protected dashboard dialog. Keep decryption and key export out of the dashboard. Extend `tests/Presentation.UnitTests/Web/Integrations/DashboardTests.cs` and `DisclosureTests.cs`. | ✅ | 2026-12-14 |
| TASK-025 | Update `docs/specs/spec-common-utilities-secrets.md` and `docs/specs/spec-common-utilities-certificates.md` with the approved behavior. In `docs/common-secrets.md`, `docs/common-utilities-certificates.md` and `docs/features-metrics.md`, document configuration, application-owned strings, disabled mode, first-use permissions, migration, rotation, backups and metrics. Compile both SQL registrations in `tests/Presentation.UnitTests/Web/Integrations/RegistrationExamplesTests.cs`. Exercise the SQL and vault switch and string service in the infrastructure tests, which already reference both adapters. | ✅ | 2026-12-14 |
| TASK-026 | Add `tests/Infrastructure.IntegrationTests/Secrets/SecretsDeploymentTests.cs`. Use the SQL Server container in `SecretDatabaseFixture.cs` for restricted identities and native backup recovery. Add an opt-in Azure SQL test to `CertificateEncryptionTests.cs` using a dedicated disposable database and managed identity. Use the matching Microsoft.Data.SqlClient.Extensions.Azure package in the test project for managed identity. In the same fixture, run the provider switch in TEST-012 using a controlled Key Vault client. Add the `src/Infrastructure.Azure/Infrastructure.Azure.csproj` project reference to `tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj` and refresh its package lock. | ✅ | 2026-12-14 |
| TASK-027 | Extend `tests/Infrastructure.IntegrationTests/EntityFramework/Secrets/SecretsScaleTests.cs` to count database operations during rewrap. Run the commands in section 6 sequentially. Record pass, failure and skip counts and the measured changes per store in this plan before marking it completed. | ✅ | 2026-12-14 |

## 3. Alternatives

- **ALT-001** Encrypt every value with RSA. RSA-OAEP has a limited input size. Wrapping the 32-byte master key keeps the existing text and binary formats and lets operators renew a certificate with one update.
- **ALT-002** Store a raw master key as a second way to open a certificate store. This would let a host bypass the private-key requirement. Select one source for normal operations.
- **ALT-003** Store temporary strings under generated secret names. That would create records, introduce write permissions and subject application data to Secrets retention. Return a self-contained encrypted value with a key ID instead.
- **ALT-004** Require a remote cryptographic service. This would exclude disconnected sites. Retain the existing provider extension point for a future remote implementation.

## 4. Dependencies

- **DEP-001** Build against the repository SDK in `global.json`. Use the existing `IEncryptionKeyProvider`, `EncryptionKeyMaterial`, keyed `EncryptionHelper`, `SecretRuntime`, `SecretFailure` and `SecretTelemetry`. Keep the shipping packages free of new dependencies. The optional managed identity test references `Microsoft.Data.SqlClient.Extensions.Azure` at the version of the repository SQL driver.
- **DEP-002** Use the named certificate registry, `CertificateRequirement`, `ICertificateBindingProvider`, `CertificateLease` and `LookupChain`. Only certificate mode depends on a registered certificate. A local certificate store or independently protected file must work without Azure.
- **DEP-003** EF Core requires the host's schema migration and readiness signal. Leave the other database adapters and their current support policies intact.
- **DEP-004** Use xUnit, Shouldly, NSubstitute and the existing Testcontainers fixtures. Use Docker for SQL Server and the existing relational regression fixtures. Supply a local RSA provider that supports OAEP-SHA256. No live vault, cloud identity or production credentials are required.

## 5. Files

All paths below are relative to the repository root. Add the named files beside the existing implementations.

| ID | Location | Scope |
| --- | --- | --- |
| FILE-001 | `src/Common.Secrets/` | Add `ISecretEncryptionService.cs` and `SecretEncryptionService.cs`. Extend registration, management, status and telemetry in TASK-001, TASK-004, TASK-007, TASK-019, TASK-021 and TASK-023. |
| FILE-002 | `src/Common.Secrets/Storage/` | Add `SecretKeyEnvelope.cs`, `ISecretKeyRepository.cs`, `CertificateKeyWrapper.cs` and `CertificateEncryptionKeyProvider.cs`. Adapt `ManagedSecretsBuilder.cs`, `SecretEncryption.cs` and `ManagedSecretStore.cs`. |
| FILE-003 | `src/Common.Utilities/Certificates/CertificatesBuilder.cs` | Validate the bootstrap dependency using the existing named requirements. |
| FILE-004 | `src/Infrastructure.EntityFramework/Secrets/` | Add `SecretEncryptionKeyEntity.cs` and `EntityFrameworkSecretsProvider.Keys.cs`. Change model mapping and gated initialization. |
| FILE-005 | `tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj` and `tests/Infrastructure.IntegrationTests/packages.lock.json` | Reference the existing direct Azure adapter in the test fixture only. |
| FILE-006 | `src/Presentation.Web/Secrets/Dashboard/` | Update `SecretsView.cs` and `Pages/Content.cshtml` for read-only protection status. |
| FILE-007 | `tests/Common.UnitTests/Secrets/`, `tests/Infrastructure.IntegrationTests/Secrets/`, `tests/Infrastructure.IntegrationTests/EntityFramework/Secrets/`, `tests/Presentation.UnitTests/Web/Integrations/` | Add the test classes named in the implementation phases and extend the existing regression fixtures. |
| FILE-008 | `src/Infrastructure.Azure/Identity/AzureKeyVaultEncryptionKeyProvider.cs` and `tests/Infrastructure.UnitTests/Azure/IntegrationSourceTests.cs` | Remove the vault master key adapter and replace its tests with provider isolation checks in TASK-013. |
| FILE-009 | `docs/specs/` and `docs/` | Update the two existing specifications and the feature guides in TASK-025 during implementation. |

## 6. Testing

| ID | Acceptance criteria |
| --- | --- |
| TEST-001 | Existing configured keys, explicit keys, historical IDs and custom providers still work without Certificates or the new table. Cover missing, blank, malformed, required and disabled settings, fluent precedence, duplicate registration and both registration orders. Disabling writes to encrypted format leaves stored bytes unchanged. The right key reads them. Missing or incorrect keys never yield ciphertext. |
| TEST-002 | Round-trip empty strings, whitespace, Unicode, embedded nulls and repeated input. Repeated encryptions produce different ciphertext. Reject null input and blank purpose with `SecretInvalidValue`. Reject wrong purpose, unknown key ID, invalid Base64, tampering, truncation and version changes. Attempt to decrypt stored payloads through the string API and vice versa. Test both length limits exactly and one byte over. Verify cancellation, unsupported providers, disabled encryption, no management permission and no named-secret side effects. |
| TEST-003 | Exercise generated RSA keys, unsupported key usage, ECDSA, a public-only certificate, missing or expired active keys, historical-only access, corrupt wrapper and mismatched context. Reject direct and indirect dependencies on protected Secrets. Verify lease disposal on failure and cancellation. |
| TEST-004 | On SQL Server, compare persisted bytes with generated sentinels. Neither the plaintext nor the unwrapped master key may appear in the database payloads. Competing initializers must converge on one wrapper. Start two hosts against one new SQL database. Count zero EF context creations, connections and commands before readiness, including on readiness loss. Test first seed, import, normal write and missing schema. |
| TEST-005 | Encrypt an application string before creating any named secret. Check that the only permitted storage mutation is initial wrapper creation. Restart with the same setup, decrypt it and verify an empty secret list. Repeat after all named secrets have been purged. Cover restricted read access after provisioning and first use denied by database permissions. |
| TEST-006 | Test same-key renewal, replacement with explicit history, removal of old keys, wrong private key, concurrent rewrap, cancelled write and retry. Compare every secret version and external ciphertext byte before and after renewal. Cold-start with the replacement key only. Confirm that the old key alone cannot open the new wrapper. |
| TEST-007 | Migrate plaintext, mixed raw key IDs, text, binary, expired, disabled and recoverable versions. Preserve logical versions and expiry. Exercise a missing historical key, restoration, interrupted migration, retry and concurrent edits. Confirm old raw credentials alone cannot read migrated values. Verify separate application string migration and keep the last valid backup readable. |
| TEST-008 | Capture logs, results on failure, metrics, tracing, configuration diagnostics and dashboard responses. Search for test plaintext, ciphertext, purposes, key material and wrapped bytes. Verify all are absent. Assert provider health and passive diagnostics produce zero key unwraps or writes. Confirm existing read and management policies. |
| TEST-009 | At 10,000 and 100,000 names, rewrap once per SQL Server database. Count exactly one successful key record update, zero secret payload reads or changes and no version scan. Verify a new process can decrypt an existing application string. Compile the provider switch, both SQL registrations and the string example. |
| TEST-010 | On SQL Server, run a disconnected deployment with local certificate material and separate provisioning and runtime identities. Deny runtime writes to the key table after provisioning. Verify the runtime can read secrets and encrypt strings. Restore a native database backup into an isolated database. Without the private key, a fresh host must fail to decrypt. With the independently recovered private key and the same store identity, it must recover both a stored secret and an external string. Verify unauthorized rewrap and replacement fail. |
| TEST-011 | Use controlled Azure SDK clients to verify native direct vault reads, versioning, managed identity, permission denial and recovery. Confirm neither string method triggers an SDK call. Verify the removed Azure key adapter is absent from the package. Run SQL master key and certificate tests with no vault configuration or client. Repeat on Azure SQL when available and record live results separately. |
| TEST-012 | Run the same compiled named-secret consumer for local development, hosted development, test and Azure production. Change only configuration and fixture dependencies. Verify text and binary lookups under identical logical names with distinct values. Assert the direct vault branch registers no EF store and the SQL branch makes no vault calls. Deny a vault read and confirm no SQL fallback. Check string round trips on encrypted SQL and explicit unsupported results on direct Key Vault. |

Tag new tests with `Feature=SecretsEncryption` and scale tests with `Category=SecretsScale`. Keep live Azure SQL checks in a separate `Category=AzureSqlLive` test selected only by the explicit command below. During implementation run the following from the repository root. Require nonempty results with no failed or skipped required cases. Review the TRX files against TEST-001 through TEST-012. Record the SQL Server recovery result separately.

```bash
set -euo pipefail
dotnet restore bITdevKit.slnx
dotnet build bITdevKit.slnx --no-restore -m:3
for project in Common.UnitTests Infrastructure.UnitTests Infrastructure.IntegrationTests Presentation.UnitTests
do
	dotnet test "tests/$project/$project.csproj" --no-build \
		--filter '(Feature=SecretsEncryption|FullyQualifiedName~Secret|FullyQualifiedName~Certificate|FullyQualifiedName~Web.Integrations|FullyQualifiedName~Azure.IntegrationSourceTests)&Category!=SecretsScale&Category!=AzureSqlLive' \
		--results-directory "$PWD/artifacts/secrets-encryption" \
		--logger "trx;LogFileName=$project.trx"
done
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build \
	--filter 'Category=SecretsScale' --results-directory "$PWD/artifacts/secrets-encryption" \
	--logger 'trx;LogFileName=scale.trx'
pwsh -File ./docs/site/scripts/build-pages.ps1
git diff --check
```

For Azure SQL qualification, use an isolated application database prepared by a provisioning identity. Read the database hostname and name from `BDK_TEST_AZURE_SQL_SERVER` and `BDK_TEST_AZURE_SQL_DATABASE`. Use managed identity, encrypted transport and server certificate validation. Scope test writes to fixture-owned data. Never drop a supplied database or print connection settings. If the deployment is unavailable, record live qualification as pending.

```bash
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build \
	--filter 'Category=AzureSqlLive' --results-directory "$PWD/artifacts/secrets-encryption" \
	--logger 'trx;LogFileName=azure-sql.trx'
```

### Qualification results

The solution build on 2026-12-14 completed with zero warnings and errors. The test runs used the filters above. After moving the mappings onto the entities, all 100 infrastructure integration cases and 80 presentation cases passed again. The integration count includes three tests of the model discovered from `ISecretsContext` sets, one per relational engine.

| Test selection | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Common unit | 80 | 0 | 0 |
| Infrastructure unit | 40 | 0 | 0 |
| Infrastructure integration | 100 | 0 | 0 |
| Presentation unit | 80 | 0 | 0 |
| Managed store scale | 10 | 0 | 0 |
| Optional Azure SQL | 0 | 0 | 1 |

The SQL Server backup test restored a native backup into a separate database. A fresh host without the matching private key could decrypt neither the stored secret nor an application string. Restoring the key independently recovered both values. A separate three-process check wrote both values, replaced the RSA key pair and then recovered both with only the replacement PFX available.

| Store | Scale and migration evidence |
| --- | --- |
| SQL Server | Rewrapping at 10,000 names and 50,000 versions, then at 100,000 names and 500,000 versions, took one key read and one key update per database. Neither operation accessed the names or versions tables. Same-key renewal left the wrapper unchanged. |
| PostgreSQL and SQLite | Both passed the managed store workloads at both sizes and the conditional key update tests. No rewrap performance claim is made for these engines. |
| LiteDB | Passed the workloads at both sizes using master key protection. Certificate wrapping is specific to EF Core. |
| Direct Azure Key Vault | Controlled SDK clients covered native operations and isolation from SQL. The string service returned an unsupported result without calling the vault. |

The release package for `Infrastructure.Azure` contains `AzureKeyVaultSecretsProvider`. Inspection of the packaged assembly confirmed that `AzureKeyVaultEncryptionKeyProvider` is absent.

The eight managed store scale runs recorded 64 workload measurements. Each run migrated 220 sampled versions. Generated reports remain local under `artifacts/secrets/` and `artifacts/secrets-encryption/`. All 17 C# examples in the Secrets guide compiled in a temporary harness.

MkDocs built the deployment guide. An existing reference in the dashboard assets README points to a missing storage usage guide. After an MSBuild worker failure during the full Release build, the documentation run reused the current Release assemblies and rebuilt the one remaining project, `Presentation.Web`. All nine DocFX metadata batches completed using these 71 assemblies. DocFX rendered the API pages successfully and the index regression passed. The generated pages include the certificate builder, string methods, migration and rewrap operations.

**Live Azure SQL qualification remains pending.** The isolated database settings were absent. No live Azure Key Vault was used.

## 7. Risks & Assumptions

- **RISK-001** The database owner can replace or roll back a whole database. Anyone with the public key can construct a new wrapped key. OAEP and the context digest alone cannot authenticate its origin. Restrict key-table writes to a trusted provisioning identity, audit those writes independently and protect backups. Sites that require protection against the database owner need an independent trust anchor.
- **RISK-002** Losing the wrapped key or every matching private key makes the stored values and external strings unrecoverable. Keep backup and certificate recovery procedures separate. Test both. A store with zero secret names can still protect application strings.
- **RISK-003** An authorized or compromised process can request plaintext and may hold cached values. Rewrap does not revoke material already obtained. If a master key leaks, generate a fresh root in a clean store, migrate application data and rotate the underlying credentials.
- **RISK-004** Changes to the EF context identity or purpose break decryption. Preserve those identifiers during deployment and restore. Version field purposes deliberately and retain a reader for old values through migration.
- **ASSUMPTION-001** A deployment trusts the application identity and its administrators. Callers authorize access to application data before invoking the service. A purpose separates cryptographic uses and does not establish a caller's permission.
- **ASSUMPTION-002** SQL deployments supply keys outside Key Vault. Custom key providers and host configuration are application code. DevKit cannot verify their upstream sources. Document this boundary without adding an Azure dependency to SQL. Remote cryptographic operations and hardware-enforced key custody are separate work.

## 8. Related Specifications / Further Reading

- [Secrets specification](../docs/specs/spec-common-utilities-secrets.md) and [Secrets guide](../docs/common-secrets.md) define existing registration, readiness and migration.
- [Certificates specification](../docs/specs/spec-common-utilities-certificates.md) and [Certificates guide](../docs/common-utilities-certificates.md) define named leases and historical usage.
- [Remote cryptographic operations](../docs/specs/spec-common-utilities-remote-cryptography.md) describes the separate future integration.
- [RSA-OAEP with SHA-256 in .NET](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.rsaencryptionpadding.oaepsha256?view=net-10.0) describes the padding used for local key wrapping.
- [Azure SQL security guidance](https://learn.microsoft.com/en-us/azure/azure-sql/database/security-best-practice?view=azuresql), [Azure Key Vault security guidance](https://learn.microsoft.com/en-us/azure/key-vault/general/secure-key-vault) and [Key Vault secret storage](https://learn.microsoft.com/en-us/azure/key-vault/secrets/about-secrets) describe deployment controls.
- [OWASP cryptographic storage guidance](https://cheatsheetseries.owasp.org/cheatsheets/Cryptographic_Storage_Cheat_Sheet.html) and [OWASP secrets management guidance](https://cheatsheetseries.owasp.org/cheatsheets/Secrets_Management_Cheat_Sheet.html) cover key separation, access control, audit and recovery.
