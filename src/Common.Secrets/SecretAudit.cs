namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Observes selected Secrets calls through the host's optional audit context.</summary>
/// <example><code>services.AddSecrets(s => s.WithInMemory().WithAuditing());</code></example>
public sealed class SecretAudit(IServiceScopeFactory scopes, bool reads, bool writes) : IAuditBoundaryRegistrationSource
{
    /// <summary>Indicates whether the host selected credential reads, including cache hits.</summary>
    /// <example><code>var selected = audit.Reads;</code></example>
    public bool Reads { get; } = reads;

    /// <summary>Declares operational coverage without opening the store or resolving an audit context.</summary>
    /// <example><code>var selections = audit.Registrations;</code></example>
    public IReadOnlyList<AuditBoundaryRegistration> Registrations { get; } =
    [
        new("Secrets", "Read", reads ? "selected" : "omitted"),
        new("Secrets", "Write", writes ? "selected" : "omitted")
    ];

    /// <summary>Returns the audit resource ID for a valid logical name without disclosing the name itself.</summary>
    /// <example><code>var id = SecretAudit.ResourceId("shipping-key");</code></example>
    public static string ResourceId(string name) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SecretNames.Normalize(name))));

    internal Task<T> ReadAsync<T>(string operation, string name, Func<Task<T>> next) where T : IResult =>
        this.Reads ? this.CaptureAsync("SecretRead", operation, name, next) : next();

    internal Task<T> WriteAsync<T>(string operation, string name, Func<Task<T>> next) where T : IResult =>
        writes ? this.CaptureAsync("SecretWrite", operation, name, next) : next();

    private Task<T> CaptureAsync<T>(string kind, string operation, string name, Func<Task<T>> next) where T : IResult =>
        AuditSourceExecutor.RunAsync(scopes, options => options.Key("secrets." + operation).Kind(kind), next,
            new() { Feature = "Secrets" },
            starting: (_, scope) =>
            {
                if (SecretNames.IsValid(name))
                {
                    scope.AddResource(new("Secret", ResourceId(name)));
                }
            },
            completed: static (scope, result) =>
            {
                if (result is Result<SecretMigrationReport> { IsSuccess: true, Value.Failed: > 0 } migration)
                {
                    // A completed batch can still contain failures. Omit the report's names and reasons.
                    scope.Complete(AuditOutcome.Failed);
                    scope.SetDetail("secrets.result", AuditValue.From("MigrationIncomplete"));
                    scope.SetDetail("secrets.failed", AuditValue.From((long)migration.Value.Failed));
                    return;
                }

                var code = SecretFailure.Code(result);
                scope.SetDetail("secrets.result", AuditValue.From(code));
                if (code is "SecretUnavailable" or "SecretThrottled" or "Timeout" or "SecretsNotReady" or "ConfigurationError"
                    or "SecretEncryption" or "SecretEncryptionDisabled" or "CircularDependency")
                {
                    scope.Complete(AuditOutcome.Failed);
                }

                if (!result.IsSuccess)
                {
                    return;
                }

                // Only retain generated version identifiers, never caller-supplied revisions or arbitrary provider metadata.
                var version = result switch
                {
                    Result<SecretInfo> info => info.Value.Version,
                    Result<SecretRecord> record => record.Value.Info.Version,
                    Result<SecretValue> text => text.Value.Info.Version,
                    Result<BinarySecretValue> binary => binary.Value.Info.Version,
                    _ => null
                };
                if (version is { Length: > 0 and <= 36 } && (version.All(char.IsAsciiDigit) || Guid.TryParse(version, out _)))
                {
                    scope.SetDetail("secrets.version", AuditValue.From(version));
                }
            }, select: static () => true);
}
