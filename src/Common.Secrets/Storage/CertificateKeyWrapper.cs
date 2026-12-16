namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

/// <summary>Encodes and verifies the versioned RSA-OAEP master key envelope used by Secrets.</summary>
/// <example><code>ef.WithEncryptionCertificate("shipping");</code></example>
public static class CertificateKeyWrapper
{
    private const int Size = EncryptionHelper.Aes256KeySizeBytes;

    internal static string Fingerprint(X509Certificate2 certificate)
    {
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is not { KeySize: >= 2048 } || !certificate.HasPrivateKey ||
            certificate.Extensions.OfType<X509KeyUsageExtension>().Any(x => !x.KeyUsages.HasFlag(X509KeyUsageFlags.KeyEncipherment)))
        {
            throw new CryptographicException();
        }

        return Convert.ToHexString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
    }

    internal static SecretKeyEnvelope Wrap(X509Certificate2 certificate, string storeId, string keyId, ReadOnlySpan<byte> key)
    {
        if (key.Length != Size)
        {
            throw new CryptographicException();
        }

        var fingerprint = Fingerprint(certificate);
        Span<byte> data = stackalloc byte[Size + SHA256.HashSizeInBytes];
        try
        {
            key.CopyTo(data);
            Context(storeId, keyId, fingerprint).CopyTo(data[Size..]);
            using var rsa = certificate.GetRSAPublicKey();
            var envelope = new SecretKeyEnvelope(1, keyId, fingerprint, rsa.Encrypt(data, RSAEncryptionPadding.OaepSHA256), Guid.NewGuid().ToString("N"));
            var verified = Unwrap(certificate, storeId, envelope);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(verified, key))
                {
                    throw new CryptographicException();
                }

                return envelope;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(verified);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    internal static byte[] Unwrap(X509Certificate2 certificate, string storeId, SecretKeyEnvelope envelope)
    {
        if (envelope.Format != 1 || envelope.KeyId is not { Length: 40 } || !envelope.KeyId.StartsWith(SecretKeyEnvelope.Prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(envelope.KeyId.AsSpan(SecretKeyEnvelope.Prefix.Length), "N", out _)
            || !Guid.TryParseExact(envelope.Revision, "N", out _) || Fingerprint(certificate) != envelope.Fingerprint)
        {
            throw new CryptographicException();
        }

        using var rsa = certificate.GetRSAPrivateKey();
        if (rsa == null || envelope.WrappedKey?.Length != rsa.KeySize / 8)
        {
            throw new CryptographicException();
        }

        var data = rsa.Decrypt(envelope.WrappedKey, RSAEncryptionPadding.OaepSHA256);
        try
        {
            if (data.Length != Size + SHA256.HashSizeInBytes ||
                !CryptographicOperations.FixedTimeEquals(data.AsSpan(Size), Context(storeId, envelope.KeyId, envelope.Fingerprint)))
            {
                throw new CryptographicException();
            }

            return data[..Size];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private static byte[] Context(string storeId, string keyId, string fingerprint)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write("bdk.secrets.wrap.v1");
        writer.Write(storeId);
        writer.Write(keyId);
        writer.Write(fingerprint);
        return SHA256.HashData(buffer.ToArray());
    }
}
