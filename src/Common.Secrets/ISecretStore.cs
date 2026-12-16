// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Describes operations supported by the selected backend before applying host permissions.</summary>
/// <example><code>var capabilities = new SecretCapabilities(List: true);</code></example>
public sealed record SecretCapabilities(
    bool List = false, bool Write = false, bool Versions = false,
    bool Recovery = false, bool ReEncrypt = false, bool Read = true, bool Probe = true,
    bool ConditionalCreate = false)
{
    /// <summary>Indicates whether retained versions can be copied into a new current version.</summary>
    /// <example><code>var enabled = capabilities.Restore;</code></example>
    public bool Restore => this.Write && this.Versions;

    /// <summary>Indicates whether the store performs local encryption maintenance.</summary>
    /// <example><code>var enabled = capabilities.Maintenance;</code></example>
    public bool Maintenance => this.ReEncrypt;
}

/// <summary>One metadata page with a continuation scoped to the current query.</summary>
/// <example><code>var next = page.ContinuationToken;</code></example>
public sealed record SecretPage(IReadOnlyList<SecretInfo> Items, string ContinuationToken = null, bool IsPartial = false);

/// <summary>Identifies the page of current or deleted metadata to retrieve.</summary>
/// <example><code>var query = new SecretQuery(Prefix: "shipping-");</code></example>
public sealed record SecretQuery(string Prefix = null, int PageSize = 50, string ContinuationToken = null, bool Deleted = false);

/// <summary>Supported operations on an existing secret.</summary>
/// <example><code>var action = SecretOperation.Disable;</code></example>
public enum SecretOperation
{
    Disable,
    Enable,
    Delete,
    Recover,
    Restore
}

/// <summary>Describes a migration without exposing any stored bytes.</summary>
/// <example><code>var count = report.Migrated;</code></example>
public sealed record SecretMigrationReport(int Migrated, int Skipped, int Failed, IReadOnlyList<string> FailedNames, IReadOnlyDictionary<string, string> FailureReasons = null);

/// <summary>Counts retained versions by storage encryption key, including deleted versions.</summary>
/// <example><code>var count = summary.Plaintext;</code></example>
public sealed record SecretEncryptionSummary(bool Enabled, long Plaintext, IReadOnlyDictionary<string, long> ByKey);

/// <summary>Creates typed failures from bounded reason codes, excluding backend messages.</summary>
/// <example><code>return SecretFailure.Of&lt;SecretInfo&gt;("SecretMissing");</code></example>
public static class SecretFailure
{
    /// <summary>Returns a known safe reason and drops arbitrary custom diagnostics.</summary>
    /// <example><code>var outcome = SecretFailure.Code(result);</code></example>
    public static string Code(IResult result)
    {
        if (result.IsSuccess)
        {
            return "Success";
        }

        var code = result.Errors.OfType<IntegrationError>().FirstOrDefault()?.Code;
        return code switch
        {
            "SecretMissing" or "SecretDeleted" or "SecretDisabled" or "SecretExpired" or "SecretInvalidName"
                or "SecretTypeMismatch" or "SecretInvalidEncoding" or "SecretTooLarge" or "SecretDenied"
                or "SecretThrottled" or "SecretUnsupported" or "SecretConflict" or "SecretPending"
                or "SecretInvalidCursor" or "SecretEncryptionDisabled" or "SecretEncryption" or "SecretRecoveryExpired" or "SecretInvalidValue"
                or "SecretsNotReady" or "ConfigurationError" or "CircularDependency" or "Timeout" => code,
            _ => "SecretUnavailable"
        };
    }

    /// <summary>Creates a failed result without a value.</summary>
    /// <example><code>return SecretFailure.Of("SecretDenied");</code></example>
    public static Result Of(string code) => Result.Failure(new IntegrationError(code, "Secret operation failed.", "Secrets"));

    /// <summary>Creates a failed typed result without a value.</summary>
    /// <example><code>return SecretFailure.Of&lt;SecretInfo&gt;("SecretMissing");</code></example>
    public static Result<T> Of<T>(string code) => Result<T>.Failure(new IntegrationError(code, "Secret operation failed.", "Secrets"));
}

/// <summary>Backend contract implemented by DevKit and custom stores. The facade enforces host policy.</summary>
/// <example><code>services.AddSecrets(s => s.WithProvider&lt;PartnerStore&gt;());</code></example>
public interface ISecretStore
{
    /// <summary>Gets the operations the store implements.</summary>
    /// <example><code>var writable = store.Capabilities.Write;</code></example>
    SecretCapabilities Capabilities => new(Probe: false);

    /// <summary>Checks the local gate before cache access. This must perform no I/O.</summary>
    /// <example><code>var ready = store.CheckReady();</code></example>
    Result CheckReady() => Result.Success();

    /// <summary>Reads the current version by name.</summary>
    /// <example><code>var record = await store.ReadAsync("shipping", token);</code></example>
    Task<Result<SecretRecord>> ReadAsync(string name, CancellationToken cancellationToken);

    /// <summary>Checks store availability without enumerating names or reading values.</summary>
    /// <example><code>var health = await store.CheckHealthAsync(token);</code></example>
    Task<Result> CheckHealthAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SecretFailure.Of("SecretUnsupported"));

    /// <summary>Gets a single metadata record.</summary>
    /// <example><code>var info = await store.GetInfoAsync("shipping", token);</code></example>
    Task<Result<SecretInfo>> GetInfoAsync(string name, CancellationToken cancellationToken) =>
        Task.FromResult(SecretFailure.Of<SecretInfo>("SecretUnsupported"));

    /// <summary>Lists key metadata only.</summary>
    /// <example><code>var page = await store.ListAsync(new(), token);</code></example>
    Task<Result<SecretPage>> ListAsync(SecretQuery query, CancellationToken cancellationToken) =>
        Task.FromResult(SecretFailure.Of<SecretPage>("SecretUnsupported"));

    /// <summary>Lists versions without exposing their payloads.</summary>
    /// <example><code>var versions = await store.ListVersionsAsync("shipping", new(), token);</code></example>
    Task<Result<SecretPage>> ListVersionsAsync(string name, SecretQuery query, CancellationToken cancellationToken) =>
        Task.FromResult(SecretFailure.Of<SecretPage>("SecretUnsupported"));

    /// <summary>Creates a new version subject to a revision check.</summary>
    /// <example><code>var info = await store.SetAsync(value, revision, token);</code></example>
    Task<Result<SecretInfo>> SetAsync(SecretRecord value, string expectedRevision, CancellationToken cancellationToken) =>
        Task.FromResult(SecretFailure.Of<SecretInfo>("SecretUnsupported"));

    /// <summary>Applies an operation to the named key and returns metadata.</summary>
    /// <example><code>var result = await store.ChangeAsync(name, SecretOperation.Delete, null, revision, token);</code></example>
    Task<Result<SecretInfo>> ChangeAsync(string name, SecretOperation operation, string version, string expectedRevision, CancellationToken cancellationToken) =>
        Task.FromResult(SecretFailure.Of<SecretInfo>("SecretUnsupported"));

    /// <summary>Returns encryption counts without reading values.</summary>
    /// <example><code>var counts = await store.GetEncryptionSummaryAsync(token);</code></example>
    Task<Result<SecretEncryptionSummary>> GetEncryptionSummaryAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SecretFailure.Of<SecretEncryptionSummary>("SecretUnsupported"));

    /// <summary>Protects retained versions with the active key.</summary>
    /// <example><code>var result = await store.ReEncryptAllAsync(token);</code></example>
    Task<Result<SecretMigrationReport>> ReEncryptAllAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SecretFailure.Of<SecretMigrationReport>("SecretUnsupported"));
}
