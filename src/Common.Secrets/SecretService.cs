namespace BridgingIT.DevKit.Common;

using System.Text;

/// <summary>Enforces host write authorization and backend capabilities independently of the presentation layer.</summary>
/// <example><code>var result = await service.SetAsync("shipping", key, token);</code></example>
public sealed class SecretService(SecretRuntime runtime, ISecretProvider provider, SecretCache cache,
    SecretChanges changes, SecretTelemetry telemetry, SecretAudit audit) : ISecretService
{
    /// <inheritdoc />
    /// <example><code>var canList = service.Capabilities.List;</code></example>
    public SecretCapabilities Capabilities => runtime.Capabilities;

    /// <inheritdoc />
    /// <example><code>var canWrite = service.AllowSecretOperations;</code></example>
    public bool AllowSecretOperations => runtime.Writes;

    /// <inheritdoc />
    /// <example><code>var page = await service.ListAsync();</code></example>
    public Task<Result<SecretPage>> ListAsync(SecretQuery query = null, CancellationToken cancellationToken = default) =>
        this.ListCoreAsync(query ?? new(), false, null, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var page = await service.ListDeletedAsync();</code></example>
    public Task<Result<SecretPage>> ListDeletedAsync(SecretQuery query = null, CancellationToken cancellationToken = default) =>
        this.ListCoreAsync(query ?? new(), true, null, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var page = await service.ListVersionsAsync(name);</code></example>
    public Task<Result<SecretPage>> ListVersionsAsync(string name, SecretQuery query = null, CancellationToken cancellationToken = default) =>
        this.ListCoreAsync(query ?? new(), false, name ?? "", cancellationToken);

    /// <inheritdoc />
    /// <example><code>var info = await service.GetInfoAsync(name);</code></example>
    public Task<Result<SecretInfo>> GetInfoAsync(string name, CancellationToken cancellationToken = default) =>
        this.InspectAsync("metadata", SecretNames.IsValid(name) ? null : "SecretInvalidName", store => store.GetInfoAsync(name, cancellationToken), cancellationToken);

    /// <inheritdoc />
    /// <example><code>var summary = await service.GetEncryptionSummaryAsync();</code></example>
    public Task<Result<SecretEncryptionSummary>> GetEncryptionSummaryAsync(CancellationToken cancellationToken = default) =>
        this.InspectAsync("counts", this.Capabilities.ReEncrypt ? null : "SecretUnsupported",
            store => store.GetEncryptionSummaryAsync(cancellationToken), cancellationToken);

    /// <inheritdoc />
    /// <example><code>await service.RefreshAsync(name);</code></example>
    public async Task<Result<SecretInfo>> RefreshAsync(string name, CancellationToken cancellationToken = default)
    {
        var result = await provider.GetValueAsync(name, true, cancellationToken);
        var info = result.IsSuccess ? Result<SecretInfo>.Success(result.Value.Info) : Result<SecretInfo>.Failure(result);
        telemetry.Audit("refresh_local", name, info.IsSuccess ? info.Value.Version : null, info);
        return info;
    }

    /// <inheritdoc />
    /// <example><code>await service.InvalidateAsync(name);</code></example>
    public Task<Result> InvalidateAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = SecretNames.IsValid(name) ? Result.Success() : SecretFailure.Of("SecretInvalidName");
        if (result.IsSuccess)
        {
            cache.Invalidate(name);
        }

        telemetry.Audit("invalidate", name, null, result);
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    /// <example><code>await service.InvalidateAllAsync();</code></example>
    public Task<Result<int>> InvalidateAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = Result<int>.Success(cache.InvalidateAll());
        telemetry.Audit("invalidate_all", "*", null, result);
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    /// <example><code>await service.SetAsync(name, text, token);</code></example>
    public Task<Result<SecretInfo>> SetAsync(string name, string value, CancellationToken cancellationToken) =>
        this.SetAsync(name, value, isSecret: true, cancellationToken: cancellationToken);

    /// <inheritdoc />
    /// <example><code>await service.SetAsync(name, text, isSecret: true);</code></example>
    public Task<Result<SecretInfo>> SetAsync(string name, string value, bool isSecret = true, string contentType = null, string description = null,
        DateTimeOffset? expiresAt = null, string expectedRevision = null, CancellationToken cancellationToken = default) =>
        this.WriteAsync("set", name, null, this.Capabilities.Write, store =>
            store.SetAsync(new(new(name, IsSecret: isSecret, Description: description, ExpiresAt: expiresAt?.ToUniversalTime(), ContentType: contentType),
                Encoding.UTF8.GetBytes(value)), expectedRevision, cancellationToken), cancellationToken, value != null);

    /// <inheritdoc />
    /// <example><code>await service.SetAsync(name, bytes);</code></example>
    public Task<Result<SecretInfo>> SetAsync(string name, ReadOnlyMemory<byte> value, string contentType = "application/octet-stream", bool isSecret = true,
        string description = null, DateTimeOffset? expiresAt = null, string expectedRevision = null, CancellationToken cancellationToken = default) =>
        this.WriteAsync("set_binary", name, null, this.Capabilities.Write, store =>
            store.SetAsync(new(new(name, IsSecret: isSecret, Description: description, ExpiresAt: expiresAt?.ToUniversalTime(), IsBinary: true,
                ContentType: contentType ?? "application/octet-stream"), value), expectedRevision, cancellationToken), cancellationToken);

    /// <inheritdoc />
    /// <example><code>await service.RestoreVersionAsync(name, version);</code></example>
    public Task<Result<SecretInfo>> RestoreVersionAsync(string name, string version, string expectedRevision = null, CancellationToken cancellationToken = default) =>
        this.ChangeAsync(name, SecretOperation.Restore, version, expectedRevision, cancellationToken);

    /// <inheritdoc />
    /// <example><code>await service.DisableAsync(name);</code></example>
    public Task<Result<SecretInfo>> DisableAsync(string name, string expectedRevision = null, CancellationToken cancellationToken = default) =>
        this.ChangeAsync(name, SecretOperation.Disable, null, expectedRevision, cancellationToken);

    /// <inheritdoc />
    /// <example><code>await service.EnableAsync(name);</code></example>
    public Task<Result<SecretInfo>> EnableAsync(string name, string expectedRevision = null, CancellationToken cancellationToken = default) =>
        this.ChangeAsync(name, SecretOperation.Enable, null, expectedRevision, cancellationToken);

    /// <inheritdoc />
    /// <example><code>await service.DeleteAsync(name);</code></example>
    public Task<Result<SecretInfo>> DeleteAsync(string name, string expectedRevision = null, CancellationToken cancellationToken = default) =>
        this.ChangeAsync(name, SecretOperation.Delete, null, expectedRevision, cancellationToken);

    /// <inheritdoc />
    /// <example><code>await service.RecoverAsync(name);</code></example>
    public Task<Result<SecretInfo>> RecoverAsync(string name, string expectedRevision = null, CancellationToken cancellationToken = default) =>
        this.ChangeAsync(name, SecretOperation.Recover, null, expectedRevision, cancellationToken);

    /// <inheritdoc />
    /// <example><code>await service.ReEncryptAllAsync();</code></example>
    public Task<Result<SecretMigrationReport>> ReEncryptAllAsync(CancellationToken cancellationToken = default) =>
        audit.WriteAsync("reencrypt", null, () => this.ReEncryptAllCoreAsync(cancellationToken));

    private async Task<Result<SecretMigrationReport>> ReEncryptAllCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var denial = this.CheckWrite(this.Capabilities.ReEncrypt);
        var result = denial != null ? SecretFailure.Of<SecretMigrationReport>(denial)
            : await runtime.RunAsync(store => store.ReEncryptAllAsync(cancellationToken), cancellationToken);
        telemetry.Audit("reencrypt", "*", null, result);
        return result;
    }

    /// <inheritdoc />
    /// <example><code>var result = await service.RewrapEncryptionKeyAsync(token);</code></example>
    public Task<Result> RewrapEncryptionKeyAsync(CancellationToken cancellationToken = default) =>
        audit.WriteAsync("rewrap", null, () => this.RewrapEncryptionKeyCoreAsync(cancellationToken));

    private async Task<Result> RewrapEncryptionKeyCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = telemetry.Start();
        var certificates = runtime.Encryption?.Certificates;
        var denial = this.CheckWrite(certificates != null && runtime.Encryption.Enabled);
        var result = denial != null ? SecretFailure.Of(denial)
            : (await runtime.RunAsync<bool>(async _ =>
            {
                var outcome = await certificates.RewrapAsync(cancellationToken);
                certificates.status = outcome.IsSuccess ? "Current" : "Rewrap failed";
                return outcome.IsSuccess ? Result<bool>.Success(true) : SecretFailure.Of<bool>(SecretFailure.Code(outcome));
            }, cancellationToken)).Unwrap();
        telemetry.Audit("rewrap", "*", null, result, started);
        return result;
    }

    /// <inheritdoc />
    /// <example><code>var report = await service.MigrateToCertificateAsync(previousKeys, token);</code></example>
    public Task<Result<SecretMigrationReport>> MigrateToCertificateAsync(IEncryptionKeyProvider previousKeys, CancellationToken cancellationToken = default) =>
        audit.WriteAsync("migrate-certificate", null, () => this.MigrateToCertificateCoreAsync(previousKeys, cancellationToken));

    private async Task<Result<SecretMigrationReport>> MigrateToCertificateCoreAsync(IEncryptionKeyProvider previousKeys, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var denial = this.CheckWrite(runtime.Store is ManagedSecretStore { Encryption.Certificates: not null, Encryption.Enabled: true });
        var result = denial != null ? SecretFailure.Of<SecretMigrationReport>(denial)
            : previousKeys == null ? SecretFailure.Of<SecretMigrationReport>("SecretInvalidValue")
            : await runtime.RunAsync(store => ((ManagedSecretStore)store).MigrateAsync(previousKeys, cancellationToken), cancellationToken);
        telemetry.Audit("migrate-certificate", "*", null, result);
        return result;
    }

    private Task<Result<SecretPage>> ListCoreAsync(SecretQuery query, bool deleted, string name, CancellationToken token)
    {
        var supported = name != null ? this.Capabilities.Versions : deleted ? this.Capabilities.Recovery : this.Capabilities.List;
        var failure = !supported ? "SecretUnsupported" : query.PageSize is <= 0 or > 1000 ? "SecretInvalidCursor"
            : name != null && !SecretNames.IsValid(name) ? "SecretInvalidName" : null;
        var request = query with { Deleted = deleted };
        return this.InspectAsync(name != null ? "versions" : deleted ? "deleted" : "list", failure,
            store => name != null ? store.ListVersionsAsync(name, request, token) : store.ListAsync(request, token), token);
    }

    private async Task<Result<T>> InspectAsync<T>(string operation, string failure, Func<ISecretStore, Task<Result<T>>> execute, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = runtime.Store == null ? SecretFailure.Of<T>("ConfigurationError")
            : failure != null ? SecretFailure.Of<T>(failure)
            : await runtime.RunAsync(execute, token);
        telemetry.RecordOperation(operation, result);
        return result;
    }

    private Task<Result<SecretInfo>> ChangeAsync(string name, SecretOperation operation, string version, string expectedRevision, CancellationToken token)
    {
        var supported = operation switch
        {
            SecretOperation.Recover => this.Capabilities.Recovery && this.Capabilities.Write,
            SecretOperation.Restore => this.Capabilities.Restore,
            _ => this.Capabilities.Write
        };
        return this.WriteAsync(operation.ToString().ToLowerInvariant(), name, version, supported,
            store => store.ChangeAsync(name, operation, version, expectedRevision, token), token,
            operation != SecretOperation.Restore || !string.IsNullOrWhiteSpace(version));
    }

    private Task<Result<SecretInfo>> WriteAsync(string operation, string name, string version, bool supported,
        Func<ISecretStore, Task<Result<SecretInfo>>> execute, CancellationToken token, bool valid = true) =>
        audit.WriteAsync(operation, name, () => this.WriteCoreAsync(operation, name, version, supported, execute, token, valid));

    private async Task<Result<SecretInfo>> WriteCoreAsync(string operation, string name, string version, bool supported,
        Func<ISecretStore, Task<Result<SecretInfo>>> execute, CancellationToken token, bool valid)
    {
        token.ThrowIfCancellationRequested();
        var denial = this.CheckWrite(supported);
        var result = denial != null ? SecretFailure.Of<SecretInfo>(denial)
            : !SecretNames.IsValid(name) ? SecretFailure.Of<SecretInfo>("SecretInvalidName")
            : !valid ? SecretFailure.Of<SecretInfo>("SecretInvalidValue")
            : await runtime.RunAsync(execute, token);
        if (result.IsSuccess)
        {
            await changes.OnCommittedAsync(name);
            version = result.Value.Version;
        }

        telemetry.Audit(operation, name, version, result);
        return result;
    }

    private string CheckWrite(bool supported) => runtime.Store == null ? "ConfigurationError"
        : !this.AllowSecretOperations ? "SecretDenied"
        : !supported ? "SecretUnsupported"
        : null;
}
