namespace BridgingIT.DevKit.Application.Notifications;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Protects notification content independently of the outbox storage provider.</summary>
/// <example><code>notifications.WithInMemoryOutbox(options => options.EncryptContent = true);</code></example>
public static class NotificationContentProtection
{
    internal const string FluentKeyProvider = "Notifications:Encryption:Fluent";
    internal const string ConfiguredKeyProvider = "Notifications:Encryption";

    private const byte Format = 1;
    // The fingerprint marks protected rows without adding columns to the store.
    private const string FingerprintPrefix = "g1:";
    private const string ContentPurpose = "devkit.notifications.content.v1";
    private const string FingerprintPurpose = "devkit.notifications.fingerprint.v1";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool IsProtected(NotificationOutboxRecord row) =>
        row.Fingerprint?.StartsWith(FingerprintPrefix, StringComparison.Ordinal) == true;

    internal static async Task<EncryptionKeyMaterial> ResolveKeyAsync(
        IServiceProvider services, string keyId, CancellationToken cancellationToken)
    {
        try
        {
            var provider = services.GetKeyedService<IEncryptionKeyProvider>(FluentKeyProvider) ??
                services.GetService<IEncryptionKeyProvider>() ??
                services.GetKeyedService<IEncryptionKeyProvider>(ConfiguredKeyProvider);
            var key = provider is null ? null : keyId is null
                ? await provider.GetActiveKeyAsync(cancellationToken).ConfigureAwait(false)
                : await provider.GetKeyAsync(keyId, cancellationToken).ConfigureAwait(false);

            if (key?.Key.Length == EncryptionHelper.Aes256KeySizeBytes && (keyId is null || key.KeyId == keyId))
                return key;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Provider failures can be transient. Keep provider diagnostics out of the outbox.
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new NotificationEncryptionKeyUnavailableException();
    }

    internal static string Fingerprint(NotificationOutboxRecord row, EncryptionKeyMaterial key, byte[] submissionHash)
    {
        var derived = EncryptionHelper.DeriveKey(key.Key.Span, FormattableString.Invariant($"{FingerprintPurpose}:{row.Id:D}"));
        try
        {
            return FingerprintPrefix + Convert.ToBase64String(HMACSHA256.HashData(derived, submissionHash));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    internal static NotificationPayload Protect(NotificationOutboxRecord row, EncryptionKeyMaterial key, NotificationPayload payload)
    {
        var keyId = Utf8.GetBytes(key.KeyId);
        if (keyId.Length > ushort.MaxValue) throw new InvalidDataException("The encryption key identifier is too long.");
        var derived = ContentKey(row, key);
        try
        {
            var message = EncryptionHelper.EncryptAesGcm(payload.Data, derived, Context(row, key.KeyId, payload.Parts.Count, -1, null));
            var headerSize = 3 + keyId.Length;
            var data = new byte[checked(headerSize + message.Length)];
            data[0] = Format;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), (ushort)keyId.Length);
            keyId.CopyTo(data, 3);
            message.CopyTo(data, headerSize);

            var messageHash = SHA256.HashData(message);
            var parts = payload.Parts.Select((part, index) =>
                EncryptionHelper.EncryptAesGcm(part, derived, Context(row, key.KeyId, payload.Parts.Count, index, messageHash))).ToArray();
            return new(data, parts);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    internal static string ReadKeyId(NotificationPayload payload) => ReadHeader(payload).KeyId;

    internal static async Task<NotificationPayload> UnprotectAsync(
        NotificationOutboxRecord row, NotificationPayload payload, Func<string, Task<EncryptionKeyMaterial>> resolveKey)
    {
        if (!IsProtected(row))
        {
            if (payload?.Data is [Format, ..]) throw new InvalidDataException("The notification protection metadata is missing.");
            return payload;
        }

        var (keyId, offset) = ReadHeader(payload);
        var key = await resolveKey(keyId).ConfigureAwait(false);
        return Unprotect(row, key, payload, offset);
    }

    private static NotificationPayload Unprotect(
        NotificationOutboxRecord row, EncryptionKeyMaterial key, NotificationPayload payload, int offset)
    {
        var derived = ContentKey(row, key);
        try
        {
            var message = payload.Data.AsSpan(offset);
            var data = EncryptionHelper.DecryptAesGcm(message, derived, Context(row, key.KeyId, payload.Parts.Count, -1, null));
            var messageHash = SHA256.HashData(message);
            var parts = payload.Parts.Select((part, index) =>
                EncryptionHelper.DecryptAesGcm(part, derived, Context(row, key.KeyId, payload.Parts.Count, index, messageHash))).ToArray();
            return new(data, parts);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    private static byte[] ContentKey(NotificationOutboxRecord row, EncryptionKeyMaterial key) =>
        EncryptionHelper.DeriveKey(key.Key.Span, FormattableString.Invariant($"{ContentPurpose}:{row.Id:D}"));

    private static byte[] Context(NotificationOutboxRecord row, string keyId, int partCount, int position, byte[] messageHash) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            Format, row.Id, row.TypeKey, row.PayloadVersion, row.Fingerprint, KeyId = keyId,
            PartCount = partCount, Position = position, MessageHash = messageHash
        });

    private static (string KeyId, int Offset) ReadHeader(NotificationPayload payload)
    {
        if (payload?.Data is not { Length: >= 3 } data || data[0] != Format)
            throw new InvalidDataException("The notification protection format is invalid.");

        var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1));
        var offset = 3 + keyLength;
        if (keyLength == 0 || data.Length <= offset)
            throw new InvalidDataException("The notification protection header is incomplete.");

        try
        {
            var keyId = Utf8.GetString(data.AsSpan(3, keyLength));
            if (!string.IsNullOrWhiteSpace(keyId)) return (keyId, offset);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("The notification key identifier is invalid.");
        }

        throw new InvalidDataException("The notification key identifier is invalid.");
    }

    internal sealed class NotificationEncryptionKeyUnavailableException : Exception;
}
