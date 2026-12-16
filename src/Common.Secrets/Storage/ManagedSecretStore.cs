namespace BridgingIT.DevKit.Common;

using System.Globalization;

/// <summary>Implements a common version lifecycle over an atomic managed repository.</summary>
/// <example><code>services.AddSecrets(s => s.WithEntityFramework&lt;AppDbContext&gt;());</code></example>
public sealed class ManagedSecretStore : ISecretStore, ISecretEncryptionStore
{
    private readonly TimeProvider clock;
    private readonly SecretTelemetry telemetry;
    internal readonly ManagedSecretsOptions Options;

    internal ManagedSecretStore(IManagedSecretRepository repository, ManagedSecretsOptions options, SecretEncryption encryption,
        TimeProvider clock, SecretTelemetry telemetry)
    {
        this.Repository = repository;
        this.Encryption = encryption;
        this.Options = options;
        this.clock = clock;
        this.telemetry = telemetry;
    }

    /// <summary>Gets the underlying repository for the selected initialization adapter.</summary>
    /// <example><code>var selected = store.Repository is EntityFrameworkSecretsProvider&lt;AppContext&gt;;</code></example>
    public IManagedSecretRepository Repository { get; }

    /// <summary>Gets the encryption policy shared by initialization and runtime operations.</summary>
    /// <example><code>var ready = store.Encryption.CheckReady();</code></example>
    public SecretEncryption Encryption { get; }

    /// <inheritdoc />
    /// <example><code>var supported = store.Capabilities.Recovery;</code></example>
    public SecretCapabilities Capabilities { get; } = new(
        List: true, Write: true, Versions: true, Recovery: true, ReEncrypt: true, ConditionalCreate: true);

    /// <inheritdoc />
    /// <example><code>var result = store.CheckReady();</code></example>
    public Result CheckReady()
    {
        var valid = this.Encryption.CheckReady();
        return valid.IsFailure ? valid : this.Repository.CheckReady();
    }

    /// <inheritdoc />
    /// <example><code>var status = await store.CheckHealthAsync(token);</code></example>
    public Task<Result> CheckHealthAsync(CancellationToken cancellationToken) =>
        this.Repository.CheckHealthAsync(cancellationToken);

    /// <inheritdoc />
    /// <example><code>var result = await store.ReadAsync(name, token);</code></example>
    public async Task<Result<SecretRecord>> ReadAsync(string name, CancellationToken cancellationToken)
    {
        var current = await this.Repository.ReadAsync(SecretNames.Normalize(name), null, cancellationToken);
        if (current.IsFailure)
        {
            return Result<SecretRecord>.Failure(current);
        }

        var failure = SecretProvider.CheckState(current.Value.Info, this.clock.GetUtcNow());
        if (failure != null)
        {
            return SecretFailure.Of<SecretRecord>(failure);
        }

        var value = await this.Encryption.UnprotectAsync(current.Value, cancellationToken);
        this.telemetry.RecordOperation("unprotect", value);
        return value;
    }

    /// <inheritdoc />
    /// <example><code>var meta = await store.GetInfoAsync(name, token);</code></example>
    public Task<Result<SecretInfo>> GetInfoAsync(string name, CancellationToken cancellationToken) =>
        this.Repository.GetInfoAsync(SecretNames.Normalize(name), cancellationToken);

    /// <inheritdoc />
    /// <example><code>var page = await store.ListAsync(new(), token);</code></example>
    public Task<Result<SecretPage>> ListAsync(SecretQuery query, CancellationToken cancellationToken) =>
        this.Repository.ListAsync(query, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var history = await store.ListVersionsAsync(name, new(), token);</code></example>
    public Task<Result<SecretPage>> ListVersionsAsync(string name, SecretQuery query, CancellationToken cancellationToken) =>
        this.Repository.ListVersionsAsync(SecretNames.Normalize(name), query, cancellationToken);

    /// <summary>Inserts a configured seed only during the adapter's exclusive initialization pass.</summary>
    /// <example><code>await store.SeedAsync(seed, token);</code></example>
    internal async Task<Result> SeedAsync(SecretRecord value, CancellationToken cancellationToken)
    {
        var valid = this.Encryption.CheckReady();
        if (valid.IsFailure || value == null || !SecretNames.IsValid(value.Info.Name))
        {
            return valid.IsFailure ? valid : SecretFailure.Of("SecretInvalidName");
        }

        var result = await this.AppendAsync(null, value, cancellationToken);
        var outcome = result.IsSuccess || SecretFailure.Code(result) == "SecretConflict"
            ? Result.Success()
            : SecretFailure.Of(SecretFailure.Code(result));
        this.telemetry.RecordOperation("seed", outcome);
        return outcome;
    }

    /// <inheritdoc />
    /// <example><code>var result = await store.SetAsync(value, revision, token);</code></example>
    public async Task<Result<SecretInfo>> SetAsync(SecretRecord value, string expectedRevision, CancellationToken cancellationToken)
    {
        var current = await this.GetInfoAsync(value.Info.Name, cancellationToken);
        if (current.IsFailure && SecretFailure.Code(current) != "SecretMissing")
        {
            return current;
        }

        var info = current.IsSuccess ? current.Value : null;
        if (expectedRevision != null && (info?.Revision ?? "") != expectedRevision)
        {
            return SecretFailure.Of<SecretInfo>("SecretConflict");
        }

        return info?.DeletedAt != null
            ? SecretFailure.Of<SecretInfo>("SecretDeleted")
            : await this.AppendAsync(info, value, cancellationToken);
    }

    /// <inheritdoc />
    /// <example><code>var result = await store.ChangeAsync(name, SecretOperation.Restore, version, revision, token);</code></example>
    public async Task<Result<SecretInfo>> ChangeAsync(string name, SecretOperation operation, string version, string expectedRevision, CancellationToken cancellationToken)
    {
        var current = await this.GetInfoAsync(name, cancellationToken);
        if (current.IsFailure)
        {
            return current;
        }

        var info = current.Value;
        if (expectedRevision != null && info.Revision != expectedRevision)
        {
            return SecretFailure.Of<SecretInfo>("SecretConflict");
        }

        if (info.DeletedAt.HasValue != (operation == SecretOperation.Recover))
        {
            return SecretFailure.Of<SecretInfo>(info.DeletedAt.HasValue ? "SecretDeleted" : "SecretConflict");
        }

        if (operation == SecretOperation.Restore)
        {
            var stored = await this.Repository.ReadAsync(SecretNames.Normalize(name), version, cancellationToken);
            if (stored.IsFailure)
            {
                return Result<SecretInfo>.Failure(stored);
            }

            var selected = await this.Encryption.UnprotectAsync(stored.Value, cancellationToken);
            return selected.IsSuccess
                ? await this.AppendAsync(info, selected.Value, cancellationToken)
                : Result<SecretInfo>.Failure(selected);
        }

        var now = this.clock.GetUtcNow();
        if (operation == SecretOperation.Recover && !(info.RecoverUntil > now))
        {
            return SecretFailure.Of<SecretInfo>("SecretRecoveryExpired");
        }

        var updated = info with
        {
            Revision = Guid.NewGuid().ToString("N"),
            UpdatedAt = now,
            Enabled = operation switch
            {
                SecretOperation.Disable => false,
                SecretOperation.Enable => true,
                _ => info.Enabled
            },
            DeletedAt = operation == SecretOperation.Delete ? now : null,
            RecoverUntil = operation == SecretOperation.Delete ? now + this.Options.RecoveryPeriod : null
        };
        var commit = await this.Repository.CommitAsync(updated, info.Revision, null, this.Options.VersionLimit, cancellationToken);
        return commit.IsSuccess ? Result<SecretInfo>.Success(updated) : Result<SecretInfo>.Failure(commit);
    }

    /// <inheritdoc />
    /// <example><code>var counts = await store.GetEncryptionSummaryAsync(token);</code></example>
    public async Task<Result<SecretEncryptionSummary>> GetEncryptionSummaryAsync(CancellationToken cancellationToken)
    {
        var result = await this.Repository.GetEncryptionSummaryAsync(cancellationToken);
        return result.IsSuccess
            ? Result<SecretEncryptionSummary>.Success(result.Value with { Enabled = this.Encryption.Enabled })
            : result;
    }

    /// <inheritdoc />
    /// <example><code>var report = await store.ReEncryptAllAsync(token);</code></example>
    public Task<Result<SecretMigrationReport>> ReEncryptAllAsync(CancellationToken cancellationToken) =>
        this.MigrateAsync(null, cancellationToken);

    internal async Task<Result<SecretMigrationReport>> MigrateAsync(IEncryptionKeyProvider previous, CancellationToken cancellationToken)
    {
        if (!this.Encryption.Enabled || this.Encryption.CheckReady().IsFailure)
        {
            return SecretFailure.Of<SecretMigrationReport>("SecretEncryption");
        }

        string targetId = null;
        if (this.Encryption.Certificates != null)
        {
            var preflight = await this.CheckMigrationAsync(previous, cancellationToken);
            if (preflight.IsFailure)
            {
                return Result<SecretMigrationReport>.Failure(preflight);
            }

            targetId = preflight.Value;
        }

        var migrated = 0;
        var skipped = 0;
        var failures = new List<string>();
        var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string cursor = null;
        do
        {
            var page = await this.Repository.ReadBatchAsync(cursor, this.Options.BatchSize, cancellationToken);
            if (page.IsFailure)
            {
                return Result<SecretMigrationReport>.Failure(page);
            }

            if (page.Value.Items.Count == 0 && cursor != null)
            {
                break;
            }

            var pinned = await this.Encryption.PinMigrationBatchAsync(targetId, cancellationToken);
            if (pinned.IsFailure)
            {
                return Result<SecretMigrationReport>.Failure(pinned);
            }

            using var active = pinned.Value;
            targetId ??= active.KeyId;
            if (active.KeyId != targetId)
            {
                return SecretFailure.Of<SecretMigrationReport>("SecretConflict");
            }

            foreach (var item in page.Value.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Encrypted && item.KeyId == targetId)
                {
                    skipped++;
                    continue;
                }

                var decoded = await this.Encryption.DecodeAsync(item, true, cancellationToken, previous);
                var outcome = SecretFailure.Code(decoded);
                if (decoded.IsSuccess)
                {
                    var protectedValue = await this.Encryption.ProtectAsync(decoded.Value, active, cancellationToken);
                    outcome = SecretFailure.Code(protectedValue);
                    if (protectedValue.IsSuccess)
                    {
                        outcome = SecretFailure.Code(await this.Repository.ReplacePayloadAsync(item, protectedValue.Value, cancellationToken));
                    }
                }

                this.telemetry.RecordOperation("migrate", outcome);
                if (outcome == "Success")
                {
                    migrated++;
                }
                else
                {
                    failures.Add(item.Info.Name);
                    reasons[item.Info.Name] = outcome;
                }
            }

            cursor = page.Value.ContinuationToken;
        }
        while (cursor != null);

        return Result<SecretMigrationReport>.Success(new(migrated, skipped, failures.Count, failures.AsReadOnly(), reasons));
    }

    private async Task<Result<string>> CheckMigrationAsync(IEncryptionKeyProvider previous, CancellationToken token)
    {
        var wrapper = await ((ISecretKeyRepository)this.Repository).ReadKeyAsync(token);
        if (wrapper.IsFailure && SecretFailure.Code(wrapper) != "SecretMissing")
        {
            return Result<string>.Failure(wrapper);
        }

        // Authenticate a sample per legacy ID before provisioning. Never replace a lost certificate key.
        var verified = new HashSet<string>(StringComparer.Ordinal);
        string cursor = null;
        do
        {
            var page = await this.Repository.ReadBatchAsync(cursor, this.Options.BatchSize, token);
            if (page.IsFailure)
            {
                return Result<string>.Failure(page);
            }

            foreach (var item in page.Value.Items)
            {
                if (!item.Encrypted && item.KeyId == null || wrapper.IsSuccess && item.Encrypted && item.KeyId == wrapper.Value.KeyId)
                {
                    continue;
                }

                if (!item.Encrypted || previous == null || string.IsNullOrWhiteSpace(item.KeyId)
                    || item.KeyId.StartsWith(SecretKeyEnvelope.Prefix, StringComparison.Ordinal))
                {
                    return SecretFailure.Of<string>("SecretEncryption");
                }

                if (verified.Add(item.KeyId))
                {
                    var sample = await this.Encryption.DecodeAsync(item, true, token, previous);
                    if (sample.IsFailure)
                    {
                        return Result<string>.Failure(sample);
                    }
                }
            }

            cursor = page.Value.ContinuationToken;
        }
        while (cursor != null);

        return Result<string>.Success(wrapper.IsSuccess ? wrapper.Value.KeyId : null);
    }

    private async Task<Result<SecretInfo>> AppendAsync(SecretInfo current, SecretRecord value, CancellationToken token)
    {
        var now = this.clock.GetUtcNow();
        var number = current == null ? 1 : checked(long.Parse(current.Version, CultureInfo.InvariantCulture) + 1);
        var info = value.Info with
        {
            Name = current?.Name ?? value.Info.Name,
            Version = number.ToString(CultureInfo.InvariantCulture),
            Revision = Guid.NewGuid().ToString("N"),
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = value.Info.ExpiresAt?.ToUniversalTime(),
            IsCurrent = true,
            DeletedAt = null,
            RecoverUntil = null
        };
        var stored = await this.Encryption.ProtectAsync(new SecretRecord(info, value.Reveal()), token);
        this.telemetry.RecordOperation("protect", stored);
        if (stored.IsFailure)
        {
            return Result<SecretInfo>.Failure(stored);
        }

        var commit = await this.Repository.CommitAsync(info, current?.Revision, stored.Value, this.Options.VersionLimit, token);
        return commit.IsSuccess ? Result<SecretInfo>.Success(info) : Result<SecretInfo>.Failure(commit);
    }
}
