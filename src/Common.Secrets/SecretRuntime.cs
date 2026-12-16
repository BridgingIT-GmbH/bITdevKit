namespace BridgingIT.DevKit.Common;

/// <summary>Validates logical names independently of a store's narrower restrictions.</summary>
/// <example><code>var key = SecretNames.Normalize("shipping");</code></example>
public static class SecretNames
{
    /// <summary>Returns the invariant lookup spelling for persisted indexes.</summary>
    /// <example><code>var normalized = SecretNames.Normalize(name);</code></example>
    public static string Normalize(string name) => name.ToUpperInvariant();

    /// <summary>Rejects empty, ambiguous, unbounded and path-like names.</summary>
    /// <example><code>if (!SecretNames.IsValid(name)) return SecretFailure.Of("SecretInvalidName");</code></example>
    public static bool IsValid(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 256
        && name is not ("." or "..") && !name.Any(c => c is '/' or '\\' || char.IsControl(c));
}

/// <summary>Represents the final host selection. Operations use its guarded backend boundary.</summary>
/// <example><code>services.AddSecrets(s => s.WithInMemory());</code></example>
public sealed class SecretRuntime
{
    internal readonly string Kind;
    internal readonly bool Writes;
    internal readonly ISecretStore Store;
    internal readonly SecretEncryption Encryption;
    internal readonly SecretCacheOptions Cache;
    internal readonly SecretCapabilities Capabilities;

    internal SecretRuntime(string kind, bool writes, ISecretStore store, SecretCacheOptions cache)
    {
        this.Kind = kind;
        this.Writes = writes;
        this.Store = store;
        this.Encryption = (store as ISecretEncryptionStore)?.Encryption;
        this.Cache = cache;
        this.Capabilities = store?.Capabilities ?? new(Read: false, Probe: false);
    }

    internal Result CheckReady()
    {
        try
        {
            var result = this.Store?.CheckReady() ?? SecretFailure.Of("ConfigurationError");

            return result.IsSuccess ? Result.Success() : SecretFailure.Of(SecretFailure.Code(result));
        }
        catch (Exception)
        {
            return SecretFailure.Of("SecretUnavailable");
        }
    }

    internal async Task<Result<T>> RunAsync<T>(Func<ISecretStore, Task<Result<T>>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ready = this.CheckReady();
        if (ready.IsFailure)
        {
            return Result<T>.Failure(ready);
        }

        try
        {
            var result = await operation(this.Store);
            return result.IsSuccess ? Result<T>.Success(result.Value) : SecretFailure.Of<T>(SecretFailure.Code(result));
        }
        catch (Exception exception)
        {
            token.ThrowIfCancellationRequested();
            return SecretFailure.Of<T>(exception switch
            {
                TimeoutException or OperationCanceledException => "Timeout",
                UnauthorizedAccessException => "SecretDenied",
                FileNotFoundException => "SecretMissing",
                _ => "SecretUnavailable"
            });
        }
    }
}
