namespace BridgingIT.DevKit.Common;

/// <summary>Audits each caller's final value result outside the shared cache and type checks.</summary>
/// <example><code>services.AddSecrets(s => s.WithEnvironment("APP_").WithAuditing());</code></example>
public sealed class AuditingSecretProvider(ISecretProvider inner, SecretAudit audit) : ISecretProvider
{
    /// <inheritdoc />
    /// <example><code>var text = await provider.GetAsync("shipping-key");</code></example>
    public Task<Result<SecretValue>> GetAsync(string name, CancellationToken cancellationToken = default) =>
        audit.ReadAsync("get", name, () => inner.GetAsync(name, cancellationToken));

    /// <inheritdoc />
    /// <example><code>var binary = await provider.GetBinaryAsync("shipping-pfx");</code></example>
    public Task<Result<BinarySecretValue>> GetBinaryAsync(string name, CancellationToken cancellationToken = default) =>
        audit.ReadAsync("get_binary", name, () => inner.GetBinaryAsync(name, cancellationToken));

    /// <inheritdoc />
    /// <example><code>var record = await provider.GetValueAsync("shipping-key", true);</code></example>
    public Task<Result<SecretRecord>> GetValueAsync(string name, bool refresh, CancellationToken cancellationToken = default) =>
        audit.ReadAsync(refresh ? "refresh" : "get_value", name, () => inner.GetValueAsync(name, refresh, cancellationToken));

    /// <inheritdoc />
    /// <example><code>var display = await provider.GetDisplayValueAsync("shipping-id", version);</code></example>
    public Task<Result<string>> GetDisplayValueAsync(string name, string expectedVersion, CancellationToken cancellationToken = default) =>
        audit.ReadAsync("display", name, () => inner.GetDisplayValueAsync(name, expectedVersion, cancellationToken));

    /// <inheritdoc />
    /// <example><code>var status = await provider.CheckHealthAsync();</code></example>
    public Task<Result> CheckHealthAsync(CancellationToken cancellationToken = default) =>
        inner.CheckHealthAsync(cancellationToken);
}
