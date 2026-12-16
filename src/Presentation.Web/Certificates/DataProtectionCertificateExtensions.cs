// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Xml;
using System.Xml.Linq;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Protects the ASP.NET Core key ring with a rotating RSA certificate.</summary>
/// <example><code>services.AddDataProtection().ProtectKeysWithNamedCertificate("current", "archive");</code></example>
public static class DataProtectionCertificateExtensions
{
    /// <summary>Wraps each new key with the named certificate. Historical names are reserved for decryption.</summary>
    /// <example><code>builder.ProtectKeysWithNamedCertificate("key-ring", "key-ring-2025");</code></example>
    public static IDataProtectionBuilder ProtectKeysWithNamedCertificate(
        this IDataProtectionBuilder builder, string name, params string[] historicalNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var history = historicalNames.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var historical in history)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(historical);
            builder.Services.AddSingleton(new CertificateRequirement(historical, "DataProtection", CertificatePurpose.HistoricalDecryption));
        }

        builder.Services.AddSingleton(new CertificateRequirement(name, "DataProtection", CertificatePurpose.Encryption));
        builder.Services.AddSingleton(new CertificateRequirement(name, "DataProtection", CertificatePurpose.Decryption));
        builder.Services.AddSingleton(new KeyRingCertificates(name, history));
        builder.Services.AddOptions<KeyManagementOptions>().Configure<IServiceProvider>((options, services) =>
            options.XmlEncryptor = new NamedEncryptor(services, name));
        return builder;
    }

    private sealed record KeyRingCertificates(string Active, string[] History);

    private sealed class NamedEncryptor(IServiceProvider services, string name) : IXmlEncryptor
    {
        public EncryptedXmlInfo Encrypt(XElement plaintextElement)
        {
            // ASP.NET Core exposes only synchronous XML encryption and decryption callbacks.
            using var lease = services.GetRequiredService<ICertificateProvider>().GetRequiredAsync(name).GetAwaiter().GetResult();
            var encryptor = new CertificateXmlEncryptor(lease.Certificate, services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance);
            return new EncryptedXmlInfo(encryptor.Encrypt(plaintextElement).EncryptedElement, typeof(NamedCertificateDecryptor));
        }
    }

    /// <summary>Resolves the private key for a persisted key-ring entry using only the configured certificate names.</summary>
    /// <remarks>ASP.NET Core persists this type's name and activates it with the host's service provider.</remarks>
    /// <example><code>var decryptor = new DataProtectionCertificateExtensions.NamedCertificateDecryptor(services);</code></example>
    public sealed class NamedCertificateDecryptor(IServiceProvider services) : IXmlDecryptor
    {
        /// <summary>Decrypts one key using the certificate identified by its embedded public certificate.</summary>
        /// <example><code>var element = decryptor.Decrypt(encryptedKey);</code></example>
        public XElement Decrypt(XElement encryptedElement)
        {
            var encoded = encryptedElement.Descendants(XName.Get("X509Certificate", SignedXml.XmlDsigNamespaceUrl)).Single().Value;
            var expected = Convert.FromBase64String(encoded);
            var names = services.GetRequiredService<KeyRingCertificates>();
            var bindings = services.GetRequiredService<ICertificateBindingProvider>();
            foreach (var name in names.History.Prepend(names.Active))
            {
                var result = bindings.GetForDecryptionAsync(name).GetAwaiter().GetResult();
                if (result.IsFailure)
                {
                    continue;
                }

                using var lease = result.Value;
                if (!lease.Certificate.RawDataMemory.Span.SequenceEqual(expected))
                {
                    continue;
                }

                using var key = lease.Certificate.GetRSAPrivateKey() ?? throw new CryptographicException();
                var document = new XmlDocument { XmlResolver = null };
                using var reader = new XElement("root", encryptedElement).CreateReader();
                document.Load(reader);
                new KeyRingXml(document, key).DecryptDocument();
                using var decrypted = new XmlNodeReader(document.DocumentElement.FirstChild);
                return XElement.Load(decrypted);
            }

            throw new CryptographicException("No configured certificate can decrypt this Data Protection key.");
        }
    }

    // Restrict XML decryption to the matching lease. The default resolver also searches the machine store.
    private sealed class KeyRingXml(XmlDocument document, RSA key) : EncryptedXml(document)
    {
        public override byte[] DecryptEncryptedKey(EncryptedKey encryptedKey) =>
            DecryptKey(encryptedKey.CipherData.CipherValue, key, encryptedKey.EncryptionMethod.KeyAlgorithm switch
            {
                XmlEncRSA15Url => false,
                XmlEncRSAOAEPUrl => true,
                _ => throw new CryptographicException("Unsupported Data Protection key algorithm.")
            });
    }
}
