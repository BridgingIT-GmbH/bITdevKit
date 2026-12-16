// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;

/// <summary>Keeps one certificate generation alive. Dispose the lease when all dependent work ends.</summary>
/// <example><code>using var lease = await certificates.GetRequiredAsync("partner");</code></example>
public sealed class CertificateLease : IDisposable
{
    private Action release;
    private readonly X509Certificate2 certificate;

    /// <summary>Creates a lease that notifies the owner exactly once on disposal.</summary>
    /// <example><code>using var lease = new CertificateLease("test", certificate, "Factory", 1, release);</code></example>
    public CertificateLease(string name, X509Certificate2 certificate, string source, long generation, Action release)
    {
        this.Name = name;
        this.certificate = certificate;
        this.Source = source;
        this.Generation = generation;
        this.release = release ?? throw new ArgumentNullException(nameof(release));
        this.Thumbprint = certificate.Thumbprint;
        this.ExpiresAt = certificate.NotAfter.ToUniversalTime();
        this.HasPrivateKey = certificate.HasPrivateKey;
    }

    /// <summary>Gets the registered logical name.</summary>
    /// <example><code>var name = lease.Name;</code></example>
    public string Name { get; }

    /// <summary>Gets the leased instance until disposal. The caller must not dispose the instance.</summary>
    /// <example><code>var publicKey = lease.Certificate.PublicKey;</code></example>
    [JsonIgnore]
    public X509Certificate2 Certificate => Volatile.Read(ref this.release) is null
        ? throw new ObjectDisposedException(nameof(CertificateLease))
        : this.certificate;

    /// <summary>Gets the source kind without the source address.</summary>
    /// <example><code>var source = lease.Source;</code></example>
    public string Source { get; }

    /// <summary>Gets the host-local identity of this version under this name.</summary>
    /// <example><code>var generation = lease.Generation;</code></example>
    public long Generation { get; }

    /// <summary>Gets the public certificate fingerprint.</summary>
    /// <example><code>var id = lease.Thumbprint;</code></example>
    public string Thumbprint { get; }

    /// <summary>Gets the UTC expiration instant.</summary>
    /// <example><code>var end = lease.ExpiresAt;</code></example>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>Gets whether a private key is present.</summary>
    /// <example><code>var privateKeyAvailable = lease.HasPrivateKey;</code></example>
    public bool HasPrivateKey { get; }

    /// <summary>Releases the certificate generation once.</summary>
    /// <example><code>lease.Dispose();</code></example>
    public void Dispose() => Interlocked.Exchange(ref this.release, null)?.Invoke();
}
