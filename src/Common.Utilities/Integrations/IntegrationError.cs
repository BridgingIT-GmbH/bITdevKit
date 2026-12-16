// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Reports a bounded integration failure without retaining exceptions, response bodies or credentials.</summary>
/// <remarks>Supply only a fixed, safe message and symbolic labels. Never include remote or user-provided text.</remarks>
/// <example><code>return Result.Failure(new IntegrationError("SecretsNotReady", "Store unavailable.", "Secrets", "Read"));</code></example>
public sealed class IntegrationError(string code, string message, string feature = "Integrations", string operation = "Resolve") : Error(message)
{
    /// <summary>Gets the stable failure reason for programmatic handling.</summary>
    /// <example><code>if (error.Code == "CircularDependency") return;</code></example>
    public string Code { get; } = Label(code);

    /// <summary>Gets the component reporting the failure.</summary>
    /// <example><code>var component = error.Feature;</code></example>
    public string Feature { get; } = Label(feature);

    /// <summary>Gets the operation that failed.</summary>
    /// <example><code>var action = error.Operation;</code></example>
    public string Operation { get; } = Label(operation);

    /// <summary>Maps a framework exception to a safe error while preserving cancellation from the caller.</summary>
    /// <example><code>return Result.Failure(IntegrationError.FromException(ex, "HttpClients", "Probe", cancellationToken));</code></example>
    public static IntegrationError FromException(Exception exception, string feature, string operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return exception switch
        {
            TimeoutException or OperationCanceledException => new("Timeout", "Operation timed out.", feature, operation),
            HttpRequestException { StatusCode: not null } => new("RemoteRejection", "Remote endpoint rejected the request.", feature, operation),
            HttpRequestException => new("NetworkError", "Remote endpoint unavailable.", feature, operation),
            _ => new("CredentialFailure", "Required credentials unavailable.", feature, operation)
        };
    }

    private static string Label(string value) => value is { Length: > 0 and <= 64 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? value : "Unknown";
}
