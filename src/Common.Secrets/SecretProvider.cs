namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Logging;

/// <summary>Provides guarded credential reads without exposing store operations.</summary>
/// <example><code>var result = await provider.GetAsync("shipping");</code></example>
public sealed class SecretProvider(SecretRuntime runtime, SecretCache cache, SecretTelemetry telemetry, ILogger<SecretProvider> logger, TimeProvider clock) : ISecretProvider
{
    /// <inheritdoc />
    /// <example><code>var text = await provider.GetAsync(name, token);</code></example>
    public async Task<Result<SecretValue>> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        var value = await this.GetValueAsync(name, false, cancellationToken);
        if (value.IsFailure)
        {
            return Result<SecretValue>.Failure(value);
        }

        return value.Value.Info.IsBinary ? SecretFailure.Of<SecretValue>("SecretTypeMismatch") : Result<SecretValue>.Success(new(value.Value));
    }

    /// <inheritdoc />
    /// <example><code>var binary = await provider.GetBinaryAsync(name, token);</code></example>
    public async Task<Result<BinarySecretValue>> GetBinaryAsync(string name, CancellationToken cancellationToken = default)
    {
        var value = await this.GetValueAsync(name, false, cancellationToken);
        if (value.IsFailure)
        {
            return Result<BinarySecretValue>.Failure(value);
        }

        return !value.Value.Info.IsBinary ? SecretFailure.Of<BinarySecretValue>("SecretTypeMismatch") : Result<BinarySecretValue>.Success(new(value.Value));
    }

    /// <inheritdoc />
    /// <example><code>var value = await provider.GetValueAsync(name, true, token);</code></example>
    public async Task<Result<SecretRecord>> GetValueAsync(string name, bool refresh, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SecretNames.IsValid(name))
        {
            return SecretFailure.Of<SecretRecord>("SecretInvalidName");
        }

        using var entry = LookupChain.Enter("Secrets", name);
        if (entry == null)
        {
            return Result<SecretRecord>.Failure(LookupChain.Cycle());
        }

        var ready = runtime.CheckReady();
        var result = ready.IsFailure
            ? Result<SecretRecord>.Failure(ready)
            : await cache.GetOrLoadAsync(name, refresh, cancellationToken);
        telemetry.RecordOperation(refresh ? "refresh" : "lookup", result);
        if (result.IsFailure)
        {
            logger.LogWarning("[Secrets] lookup failed (name={SecretName}, reason={Reason})", name, SecretFailure.Code(result));
        }

        return result;
    }

    /// <inheritdoc />
    /// <example><code>var display = await provider.GetDisplayValueAsync(name, version, token);</code></example>
    public async Task<Result<string>> GetDisplayValueAsync(string name, string expectedVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SecretNames.IsValid(name))
        {
            return SecretFailure.Of<string>("SecretInvalidName");
        }

        using var entry = LookupChain.Enter("Secrets", name);
        if (entry == null)
        {
            return Result<string>.Failure(LookupChain.Cycle());
        }

        // Do not share a read that started before the disclosure request.
        var value = await runtime.RunAsync(store => store.ReadAsync(name, cancellationToken), cancellationToken);
        if (value.IsFailure)
        {
            return Result<string>.Failure(value);
        }

        if (CheckValue(name, value.Value, clock.GetUtcNow()) is { } failure)
        {
            return SecretFailure.Of<string>(failure);
        }

        var info = value.Value.Info;
        if (string.IsNullOrEmpty(expectedVersion) || info.Version != expectedVersion || info.IsBinary || info.IsSecret)
        {
            return SecretFailure.Of<string>("SecretDenied");
        }

        return Result<string>.Success(new SecretValue(value.Value).GetDisplayValue());
    }

    /// <inheritdoc />
    /// <example><code>var health = await provider.CheckHealthAsync(token);</code></example>
    public async Task<Result> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ready = runtime.CheckReady();
        if (ready.IsFailure)
        {
            return ready;
        }

        try
        {
            var result = await runtime.Store.CheckHealthAsync(cancellationToken);
            return result.IsSuccess ? Result.Success() : SecretFailure.Of(SecretFailure.Code(result));
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return SecretFailure.Of("SecretUnavailable");
        }
    }

    internal static string CheckValue(string name, SecretRecord value, DateTimeOffset now) =>
        value == null || !string.Equals(name, value.Info.Name, StringComparison.OrdinalIgnoreCase)
            ? "SecretUnavailable"
            : CheckState(value.Info, now) ?? (value.HasValidEncoding() ? null : "SecretInvalidEncoding");

    internal static string CheckState(SecretInfo info, DateTimeOffset now) =>
        info.DeletedAt.HasValue ? "SecretDeleted"
        : !info.IsCurrent ? "SecretMissing"
        : !info.Enabled ? "SecretDisabled"
        : info.ExpiresAt <= now ? "SecretExpired"
        : null;
}
