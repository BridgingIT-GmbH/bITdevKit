namespace BridgingIT.DevKit.Common;

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

public static partial class EncryptionHelper
{
    private const string KeyedPurposePrefix = "devkit.content.encryption.v1:";
    private const int DefaultStreamPayloadLimit = 16 * 1024 * 1024;
    private const int KeyedHeaderSize = 6;
    internal const int MaxKeyedOverhead = KeyedHeaderSize + ushort.MaxValue + GcmOverhead;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Encrypts bytes with the provider's active key and records its ID in an authenticated envelope.</summary>
    /// <param name="source">The plaintext bytes.</param>
    /// <param name="keyProvider">The provider that resolves the active 32-byte key.</param>
    /// <param name="purpose">A stable, application-defined purpose required again when decrypting.</param>
    /// <param name="cancellationToken">The token used to cancel key resolution.</param>
    /// <example>
    /// <code>
    /// var keys = new Dictionary&lt;string, byte[]&gt;
    /// {
    ///     ["current"] = EncryptionHelper.GenerateAesKey()
    /// };
    /// var provider = new DictionaryEncryptionKeyProvider("current", keys);
    /// var encrypted = await EncryptionHelper.EncryptAsync("Private report"u8.ToArray(), provider, "report-export", cancellationToken);
    /// </code>
    /// </example>
    public static async Task<byte[]> EncryptAsync(
        ReadOnlyMemory<byte> source, IEncryptionKeyProvider keyProvider, string purpose, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        cancellationToken.ThrowIfCancellationRequested();

        var material = await keyProvider.GetActiveKeyAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The active encryption key is unavailable.");
        cancellationToken.ThrowIfCancellationRequested();

        var keyId = StrictUtf8.GetBytes(material.KeyId);
        if (keyId.Length > ushort.MaxValue)
            throw new InvalidOperationException("The active encryption key identifier is too long.");

        var headerLength = KeyedHeaderSize + keyId.Length;
        var envelope = new byte[checked(headerLength + source.Length + GcmOverhead)];
        "BDK\x01"u8.CopyTo(envelope);
        BinaryPrimitives.WriteUInt16LittleEndian(envelope.AsSpan(4), (ushort)keyId.Length);
        keyId.CopyTo(envelope, KeyedHeaderSize);
        var key = DeriveKey(material.Key.Span, KeyedPurposePrefix + purpose);
        try
        {
            EncryptAesGcm(source.Span, key, envelope.AsSpan(0, headerLength), envelope.AsSpan(headerLength));
            return envelope;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Authenticates and decrypts a keyed envelope using its stored key ID and the original purpose.</summary>
    /// <param name="source">The complete envelope produced by the keyed overload.</param>
    /// <param name="keyProvider">The provider that resolves the recorded 32-byte key.</param>
    /// <param name="purpose">The same application-defined purpose used during encryption.</param>
    /// <param name="cancellationToken">The token used to cancel key resolution.</param>
    /// <example>
    /// <code>
    /// var keys = new Dictionary&lt;string, byte[]&gt;
    /// {
    ///     ["previous"] = EncryptionHelper.GenerateAesKey(),
    ///     ["current"] = EncryptionHelper.GenerateAesKey()
    /// };
    /// var original = new DictionaryEncryptionKeyProvider("previous", keys);
    /// var rotated = new DictionaryEncryptionKeyProvider("current", keys);
    /// var encrypted = await EncryptionHelper.EncryptAsync("Private report"u8.ToArray(), original, "report-export", cancellationToken);
    /// var plaintext = await EncryptionHelper.DecryptAsync(encrypted, rotated, "report-export", cancellationToken);
    /// // The envelope identifies "previous", so the rotated provider reads the old key.
    /// </code>
    /// </example>
    public static async Task<byte[]> DecryptAsync(
        ReadOnlyMemory<byte> source, IEncryptionKeyProvider keyProvider, string purpose, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        cancellationToken.ThrowIfCancellationRequested();

        var (keyId, headerLength) = ReadKeyedHeader(source.Span);
        var material = await keyProvider.GetKeyAsync(keyId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (material is null || !string.Equals(material.KeyId, keyId, StringComparison.Ordinal))
            throw new InvalidOperationException("The historical encryption key is unavailable.");

        var key = DeriveKey(material.Key.Span, KeyedPurposePrefix + purpose);
        try
        {
            return DecryptAesGcm(source.Span[headerLength..], key, source.Span[..headerLength]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Encrypts a UTF-8 string and returns its authenticated envelope as Base64, or null for a null string.</summary>
    /// <example>
    /// <code>
    /// var keys = new Dictionary&lt;string, byte[]&gt; { ["current"] = EncryptionHelper.GenerateAesKey() };
    /// var provider = new DictionaryEncryptionKeyProvider("current", keys);
    /// const string purpose = "report-export";
    /// var encoded = await EncryptionHelper.EncryptAsync("Private report", provider, purpose, cancellationToken);
    /// // Store the Base64 string and retain the key for future reads.
    /// </code>
    /// </example>
    public static async Task<string> EncryptAsync(
        string source, IEncryptionKeyProvider keyProvider, string purpose, CancellationToken cancellationToken = default)
    {
        if (source is null) return null;

        var bytes = StrictUtf8.GetBytes(source);
        try
        {
            return Convert.ToBase64String(await EncryptAsync(bytes, keyProvider, purpose, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Decrypts a Base64 envelope to a UTF-8 string, or returns null for a null string.</summary>
    /// <example>
    /// <code>
    /// var keys = new Dictionary&lt;string, byte[]&gt; { ["current"] = EncryptionHelper.GenerateAesKey() };
    /// var provider = new DictionaryEncryptionKeyProvider("current", keys);
    /// const string purpose = "report-export";
    /// var encoded = await EncryptionHelper.EncryptAsync("Private report", provider, purpose, cancellationToken);
    /// var text = await EncryptionHelper.DecryptAsync(encoded, provider, purpose, cancellationToken);
    /// // text contains "Private report".
    /// </code>
    /// </example>
    public static async Task<string> DecryptAsync(
        string source, IEncryptionKeyProvider keyProvider, string purpose, CancellationToken cancellationToken = default)
    {
        if (source is null) return null;

        var bytes = await DecryptAsync(Convert.FromBase64String(source), keyProvider, purpose, cancellationToken).ConfigureAwait(false);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Encrypts a stream into a single authenticated envelope and leaves both streams open.</summary>
    /// <remarks>Buffers the remaining input. The default plaintext limit is 16 MiB.</remarks>
    /// <example>
    /// <code>
    /// var keys = new Dictionary&lt;string, byte[]&gt; { ["current"] = EncryptionHelper.GenerateAesKey() };
    /// var provider = new DictionaryEncryptionKeyProvider("current", keys);
    /// using var source = new MemoryStream("Private report"u8.ToArray());
    /// using var encrypted = new MemoryStream();
    /// await EncryptionHelper.EncryptAsync(source, encrypted, provider, "report-export",
    ///     maxPayloadBytes: 1024 * 1024, cancellationToken: cancellationToken);
    /// // Both streams remain open. Rewind encrypted.Position before reading the envelope.
    /// </code>
    /// </example>
    public static async Task EncryptAsync(
        Stream source, Stream destination, IEncryptionKeyProvider keyProvider, string purpose,
        int maxPayloadBytes = DefaultStreamPayloadLimit, CancellationToken cancellationToken = default)
    {
        ValidateKeyedStreams(source, destination, maxPayloadBytes);
        var bytes = await ReadBoundedAsync(source, maxPayloadBytes, cancellationToken).ConfigureAwait(false);
        try
        {
            var encrypted = await EncryptAsync(bytes, keyProvider, purpose, cancellationToken).ConfigureAwait(false);
            await destination.WriteAsync(encrypted, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Authenticates the entire envelope before writing plaintext and leaves both streams open.</summary>
    /// <remarks>Buffers the remaining input. The default plaintext limit is 16 MiB.</remarks>
    /// <example>
    /// <code>
    /// var keys = new Dictionary&lt;string, byte[]&gt; { ["current"] = EncryptionHelper.GenerateAesKey() };
    /// var provider = new DictionaryEncryptionKeyProvider("current", keys);
    /// const string purpose = "report-export";
    /// using var source = new MemoryStream("Private report"u8.ToArray());
    /// using var encrypted = new MemoryStream();
    /// using var destination = new MemoryStream();
    /// await EncryptionHelper.EncryptAsync(source, encrypted, provider, purpose, cancellationToken: cancellationToken);
    /// encrypted.Position = 0;
    /// await EncryptionHelper.DecryptAsync(encrypted, destination, provider, purpose, cancellationToken: cancellationToken);
    /// var plaintext = destination.ToArray();
    /// </code>
    /// </example>
    public static async Task DecryptAsync(
        Stream source, Stream destination, IEncryptionKeyProvider keyProvider, string purpose,
        int maxPayloadBytes = DefaultStreamPayloadLimit, CancellationToken cancellationToken = default)
    {
        ValidateKeyedStreams(source, destination, maxPayloadBytes);
        var encrypted = await ReadBoundedAsync(source, maxPayloadBytes + MaxKeyedOverhead, cancellationToken).ConfigureAwait(false);
        var (_, headerLength) = ReadKeyedHeader(encrypted);
        if (encrypted.Length - headerLength - GcmOverhead > maxPayloadBytes)
            throw new InvalidDataException("The payload exceeds the configured size limit.");

        var bytes = await DecryptAsync(encrypted, keyProvider, purpose, cancellationToken).ConfigureAwait(false);
        try
        {
            await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static (string KeyId, int HeaderLength) ReadKeyedHeader(ReadOnlySpan<byte> source)
    {
        if (source.Length < KeyedHeaderSize || !source.StartsWith("BDK\x01"u8))
            throw new InvalidDataException("The keyed encryption envelope format is invalid.");

        var keyIdLength = BinaryPrimitives.ReadUInt16LittleEndian(source[4..]);
        var headerLength = KeyedHeaderSize + keyIdLength;
        if (keyIdLength == 0 || source.Length < headerLength + GcmOverhead)
            throw new InvalidDataException("The keyed encryption envelope is incomplete.");

        try
        {
            var keyId = StrictUtf8.GetString(source.Slice(KeyedHeaderSize, keyIdLength));
            if (!string.IsNullOrWhiteSpace(keyId)) return (keyId, headerLength);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("The keyed encryption envelope contains an invalid key ID.");
        }

        throw new InvalidDataException("The keyed encryption envelope contains an invalid key ID.");
    }

    private static void ValidateKeyedStreams(Stream source, Stream destination, int maxPayloadBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPayloadBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPayloadBytes, int.MaxValue - MaxKeyedOverhead);

        if (ReferenceEquals(source, destination))
            throw new ArgumentException("Source and destination must be different streams.", nameof(destination));
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream source, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (read > limit - buffer.Length)
                    throw new InvalidDataException("The payload exceeds the configured size limit.");
                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
        }
    }
}
