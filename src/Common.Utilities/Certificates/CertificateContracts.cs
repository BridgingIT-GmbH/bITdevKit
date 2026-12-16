// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Determines who releases a certificate after its last use.</summary>
/// <example><code>builder.WithOwnership(CertificateOwnership.Borrowed);</code></example>
public enum CertificateOwnership
{
    Owned,
    Borrowed
}

/// <summary>Specifies the first opportunity to obtain a registered certificate.</summary>
/// <example><code>var lazy = status.LoadingMode == CertificateLoadingMode.OnDemand;</code></example>
public enum CertificateLoadingMode
{
    OnStartup,
    InBackground,
    OnDemand
}

/// <summary>Controls readiness when a name has no usable certificate.</summary>
/// <example><code>var required = status.FailurePolicy == CertificateFailurePolicy.Required;</code></example>
public enum CertificateFailurePolicy
{
    Required,
    Optional
}

/// <summary>Describes the initial load independently of subsequent replacement attempts.</summary>
/// <example><code>var pending = status.LoadState == CertificateLoadState.Loading;</code></example>
public enum CertificateLoadState
{
    NotLoaded,
    Loading,
    Deferred,
    Loaded,
    Failed
}

/// <summary>Tracks the UTC validity window independently of source and replacement errors.</summary>
/// <example><code>var renew = status.Validity == CertificateValidity.Critical;</code></example>
public enum CertificateValidity
{
    Unknown,
    NotYetValid,
    Valid,
    ExpiringSoon,
    Critical,
    Expired
}

/// <summary>Provides a named lease that must remain alive through the operation using it.</summary>
/// <example><code>using var lease = await certificates.GetRequiredAsync("shipping-client");</code></example>
public interface ICertificateProvider
{
    /// <summary>Acquires a validated certificate or returns a typed error without a lease.</summary>
    /// <example><code>var result = await provider.GetAsync("shipping-client", cancellationToken);</code></example>
    Task<Result<CertificateLease>> GetAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Offers an explicit throwing alternative for hosts that cannot proceed without a certificate.</summary>
/// <example><code>using var lease = await provider.GetRequiredAsync("listener");</code></example>
public static class CertificateProviderExtensions
{
    /// <summary>Acquires a named lease or throws the DevKit result exception.</summary>
    /// <example><code>using var lease = await provider.GetRequiredAsync("listener");</code></example>
    public static async Task<CertificateLease> GetRequiredAsync(this ICertificateProvider provider, string name, CancellationToken cancellationToken = default)
        => (await provider.GetAsync(name, cancellationToken).ConfigureAwait(false)).ThrowIfFailed().Value;
}

/// <summary>Loads one candidate for an application-specific certificate source.</summary>
/// <example><code>builder.FromProvider&lt;PartnerCertificateSource&gt;();</code></example>
public interface ICertificateSource
{
    /// <summary>Returns a candidate owned by DevKit unless the registration declares it borrowed.</summary>
    /// <example><code>var candidate = await source.LoadAsync("partner", cancellationToken);</code></example>
    Task<Result<X509Certificate2>> LoadAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Inspects local status without invoking certificate or credential sources.</summary>
/// <example><code>var registrations = statusProvider.GetAll().ThrowIfFailed().Value;</code></example>
public interface ICertificateStatusProvider
{
    /// <summary>Returns all registered names including those waiting for their first load.</summary>
    /// <example><code>var statuses = provider.GetAll();</code></example>
    Result<IReadOnlyList<CertificateStatus>> GetAll();

    /// <summary>Reads one registered name, even if its certificate is missing.</summary>
    /// <example><code>var status = provider.GetStatus("listener");</code></example>
    Result<CertificateStatus> GetStatus(string name);
}

/// <summary>Performs explicit operations on existing certificate registrations.</summary>
/// <example><code>var change = await actions.ReloadAsync("partner");</code></example>
public interface ICertificateOperations
{
    /// <summary>Starts an unused on-demand registration.</summary>
    /// <example><code>var outcome = await actions.LoadAsync("partner");</code></example>
    Task<Result<CertificateStatus>> LoadAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Checks an active certificate without fetching another candidate.</summary>
    /// <example><code>var outcome = await actions.ValidateAsync("partner");</code></example>
    Task<Result<CertificateStatus>> ValidateAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Checks a reloadable source, bypassing cached certificate inputs.</summary>
    /// <example><code>var outcome = await actions.ReloadAsync("partner");</code></example>
    Task<Result<CertificateStatus>> ReloadAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Bypasses a pending retry delay for a previous failure.</summary>
    /// <example><code>var outcome = await actions.RetryAsync("partner");</code></example>
    Task<Result<CertificateStatus>> RetryAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Reports each registration's outcome, including skipped and failed checks.</summary>
    /// <example><code>var outcomes = await actions.ReloadAllAsync();</code></example>
    Task<Result<IReadOnlyList<CertificateStatus>>> ReloadAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>Describes an operation by its safe reason code and completion time.</summary>
/// <example><code>var last = status.History.LastOrDefault();</code></example>
public sealed record CertificateAttempt(DateTimeOffset CompletedAt, string Outcome, string ErrorCode, TimeSpan Duration);

/// <summary>Lists the public fields of an observed certificate without retaining the certificate or source settings.</summary>
/// <example><code>var issuer = status.Details?.Issuer;</code></example>
public sealed record CertificateDetails(
    string Subject,
    string Issuer,
    string SerialNumber,
    string Thumbprint,
    string SubjectAlternativeNames,
    DateTimeOffset NotBefore,
    DateTimeOffset ExpiresAt,
    bool HasPrivateKey,
    string KeyAlgorithm,
    int KeySize,
    string SignatureAlgorithm,
    string KeyUsage,
    string ExtendedKeyUsage);

/// <summary>Reports observed local state. A null health value contributes no severity to readiness.</summary>
/// <example><code>var expires = provider.GetStatus("listener").Value.ExpiresAt;</code></example>
public sealed record CertificateStatus(
    string Name,
    string Source,
    CertificateLoadingMode LoadingMode,
    CertificateFailurePolicy FailurePolicy,
    CertificateLoadState LoadState,
    CertificateValidity Validity,
    CertificateDetails Details,
    long Generation,
    bool IsAvailable,
    HealthStatus? Health,
    DateTimeOffset? LastLoadedAt,
    DateTimeOffset? LastReplacedAt,
    DateTimeOffset? LastRecoveredAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? NextCheckAt,
    DateTimeOffset? LastFailureAt,
    string LastFailure,
    string LastOutcome,
    string ErrorCode,
    IReadOnlyList<string> ValidationFailures,
    IReadOnlyList<CertificateAttempt> History,
    int ActiveLeases,
    long Acquisitions,
    TimeSpan WarnBeforeExpiration,
    TimeSpan CriticalBeforeExpiration,
    bool AutoReload,
    bool FailOnReloadError,
    TimeSpan ReloadInterval,
    TimeSpan LoadTimeout,
    string SecretName,
    string PasswordSecretName,
    IReadOnlyList<string> Consumers)
{
    /// <summary>Gets the observed UTC expiry, if known.</summary>
    /// <example><code>var end = status.ExpiresAt;</code></example>
    public DateTimeOffset? ExpiresAt => this.Details?.ExpiresAt;

    /// <summary>Gets the public fingerprint, if known.</summary>
    /// <example><code>var id = status.Thumbprint;</code></example>
    public string Thumbprint => this.Details?.Thumbprint;

    /// <summary>Gets whether private material was observed.</summary>
    /// <example><code>var canSign = status.HasPrivateKey == true;</code></example>
    public bool? HasPrivateKey => this.Details?.HasPrivateKey;
}
