// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.Azure;

using System.Security.Cryptography.X509Certificates;
using BridgingIT.DevKit.Common;
using global::Azure;
using global::Azure.Security.KeyVault.Certificates;

/// <summary>Loads one vault certificate version. Explicit public-only mode needs no backing-secret permission.</summary>
/// <example><code>var result = await new KeyVaultCertificateSource(client, version, true).LoadAsync("shipping");</code></example>
public sealed class KeyVaultCertificateSource : ICertificateSource
{
    private readonly string version;
    private readonly bool? requirePrivateKey;
    private readonly Uri vaultUri;
    private readonly AzureCredentialOptions identity;
    private CertificateClient client;

    /// <summary>Uses a host-owned client. Set requirePrivateKey to false to request only public material.</summary>
    /// <example><code>var source = new KeyVaultCertificateSource(client, requirePrivateKey: false);</code></example>
    public KeyVaultCertificateSource(CertificateClient client, string version = null, bool? requirePrivateKey = null)
    {
        this.client = client;
        this.version = version;
        this.requirePrivateKey = requirePrivateKey;
    }

    internal KeyVaultCertificateSource(Uri vaultUri, AzureCredentialOptions identity, string version, bool? requirePrivateKey)
        : this(null, version, requirePrivateKey)
    {
        this.vaultUri = vaultUri;
        this.identity = identity;
    }

    /// <summary>Returns a fresh, owned certificate or a sanitized failure. An omitted version follows the current version.</summary>
    /// <example><code>var result = await source.LoadAsync("shipping", cancellationToken);</code></example>
    public Task<Result<X509Certificate2>> LoadAsync(string name, CancellationToken cancellationToken = default) =>
        this.LoadAsync(null, name, cancellationToken);

    internal async Task<Result<X509Certificate2>> LoadAsync(IServiceProvider services, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!AzureCredentialOptions.IsValidName(name) || (this.version != null && !AzureCredentialOptions.IsValidName(this.version)))
        {
            return Failure("ConfigurationError");
        }

        try
        {
            if (this.client == null)
            {
                if (!AzureCredentialOptions.IsValidVault(this.vaultUri) || this.identity?.Resolve(services) is not { IsSuccess: true } choice)
                {
                    return Failure("ConfigurationError");
                }

                this.client = new CertificateClient(this.vaultUri, choice.Value);
            }

            if (this.requirePrivateKey == false)
            {
                var bytes = this.version == null
                    ? (await this.client.GetCertificateAsync(name, cancellationToken).ConfigureAwait(false)).Value.Cer
                    : (await this.client.GetCertificateVersionAsync(name, this.version, cancellationToken).ConfigureAwait(false)).Value.Cer;
                return Result<X509Certificate2>.Success(X509CertificateLoader.LoadCertificate(bytes));
            }

            // The SDK resolves the backing secret of this certificate version, including during rotation.
            var options = new DownloadCertificateOptions(name)
            {
                Version = this.version,
                KeyStorageFlags = X509KeyStorageFlags.EphemeralKeySet
            };
            var certificate = (await this.client.DownloadCertificateAsync(options, cancellationToken).ConfigureAwait(false)).Value;
            if (certificate == null || (this.requirePrivateKey == true && !certificate.HasPrivateKey))
            {
                certificate?.Dispose();
                return Failure("CertificatePrivateKeyMissing");
            }

            return Result<X509Certificate2>.Success(certificate);
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(exception is RequestFailedException { Status: 404 } ? "CertificateMissing" : "CertificateLoadFailed");
        }
    }

    private static Result<X509Certificate2> Failure(string code) =>
        Result<X509Certificate2>.Failure(new IntegrationError(code, "Vault certificate unavailable.", "Certificates", "Load"));
}
