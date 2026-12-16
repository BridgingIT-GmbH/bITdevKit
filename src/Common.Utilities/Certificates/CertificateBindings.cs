// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Names a consuming operation whose checks must be preserved across modules.</summary>
/// <example><code>var purpose = CertificatePurpose.ClientAuthentication;</code></example>
public enum CertificatePurpose
{
    Signing,
    SignatureValidation,
    ClientAuthentication,
    ServerAuthentication,
    Encryption,
    Decryption,
    HistoricalDecryption,
    CertificateAuthority
}

/// <summary>Declares a host integration's usage independently of registration order.</summary>
/// <example><code>services.AddSingleton(new CertificateRequirement("partner", "HttpClients:partner", CertificatePurpose.ClientAuthentication));</code></example>
public sealed record CertificateRequirement(string Name, string Consumer, CertificatePurpose Purpose);

/// <summary>Supplies certificate requirements that depend on the final host configuration.</summary>
/// <example><code>var requirements = source();</code></example>
internal delegate IEnumerable<CertificateRequirement> CertificateRequirementSource();

/// <summary>Exposes host-local binding changes and historical Data Protection keys.</summary>
/// <example><code>bindings.Changed += OnCertificateReplaced;</code></example>
public interface ICertificateBindingProvider
{
    /// <summary>Signals the logical name on initial publication and actual replacement.</summary>
    /// <example><code>bindings.Changed += RefreshBoundKeys;</code></example>
    event Action<string> Changed;

    /// <summary>Acquires a certificate declared for decrypting existing keys, including explicitly designated history.</summary>
    /// <example><code>var result = await bindings.GetForDecryptionAsync("archived");</code></example>
    Task<Result<CertificateLease>> GetForDecryptionAsync(string name, CancellationToken cancellationToken = default);
}
