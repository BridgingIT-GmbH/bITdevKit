// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Applies reversible AES encryption with active-write and historical-read key resolution.</summary>
/// <param name="keyProvider">
/// The key provider used to resolve the active key for writes and the persisted key identifier for reads.
/// </param>
/// <param name="appliesToWrites">Whether to encrypt new writes.</param>
/// <remarks>
/// Encryption delegates cryptographic operations to <see cref="EncryptionHelper" />. Key material is never persisted in
/// transform metadata; only the non-secret key identifier is stored so rotated historical keys remain readable.
/// </remarks>
/// <example><code>var transform = new EncryptionDocumentPayloadTransform(keyProvider);</code></example>
public sealed class EncryptionDocumentPayloadTransform(IEncryptionKeyProvider keyProvider, bool appliesToWrites) : IDocumentPayloadTransform
{
    /// <summary>Creates a transform that encrypts new writes and decrypts existing payloads.</summary>
    /// <example><code>var transform = new EncryptionDocumentPayloadTransform(keyProvider);</code></example>
    public EncryptionDocumentPayloadTransform(IEncryptionKeyProvider keyProvider) : this(keyProvider, true) { }

    /// <inheritdoc />
    /// <example><code>var id = transform.Identifier;</code></example>
    public string Identifier => EncryptionHelper.AesCbcPkcs7Algorithm;

    /// <inheritdoc />
    /// <example><code>var enabled = transform.AppliesToWrites;</code></example>
    public bool AppliesToWrites => appliesToWrites;

    /// <inheritdoc />
    /// <example><code>var encrypted = await transform.WriteAsync(bytes, metadata, cancellationToken);</code></example>
    public async ValueTask<byte[]> WriteAsync(byte[] content, PropertyBag metadata, CancellationToken cancellationToken = default)
    {
        if (!this.AppliesToWrites) return content;
        var material = keyProvider is null ? null : await keyProvider.GetActiveKeyAsync(cancellationToken);
        if (material is null) throw new InvalidOperationException("No active document encryption key is available.");
        metadata.Set("bdk_encryption_key_id", material.KeyId);
        return await EncryptionHelper.EncryptAsync(content, material.Key.ToArray(), cancellationToken);
    }

    /// <inheritdoc />
    /// <example><code>var plaintext = await transform.ReadAsync(bytes, metadata, cancellationToken);</code></example>
    public async ValueTask<byte[]> ReadAsync(byte[] content, PropertyBag metadata, CancellationToken cancellationToken = default)
    {
        var keyId = metadata.Get<string>("bdk_encryption_key_id");
        var material = keyProvider is null ? null : await keyProvider.GetKeyAsync(keyId, cancellationToken);
        if (material is null) throw new InvalidOperationException("The document encryption key is unavailable.");
        return await EncryptionHelper.DecryptAsync(content, material.Key.ToArray(), cancellationToken);
    }
}
