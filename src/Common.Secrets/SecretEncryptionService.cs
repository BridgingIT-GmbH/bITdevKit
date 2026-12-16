namespace BridgingIT.DevKit.Common;

using System.Text;

/// <summary>Applies the selected store's readiness and encryption policy to application strings.</summary>
/// <example><code>var result = await encryption.EncryptAsync(value, "shipping.reference.v1");</code></example>
public sealed class SecretEncryptionService(SecretRuntime runtime, SecretTelemetry telemetry, TimeProvider clock) : ISecretEncryptionService
{
    private const int MaxBytes = 1024 * 1024;
    private const int MaxBase64Length = (MaxBytes + EncryptionHelper.MaxKeyedOverhead + 2) / 3 * 4;
    private const string Prefix = "bdk1.";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <inheritdoc />
    /// <example><code>var encrypted = await encryption.EncryptAsync(value, "shipping.reference.v1");</code></example>
    public Task<Result<string>> EncryptAsync(string plaintext, string purpose, CancellationToken cancellationToken = default) =>
        this.RunAsync(plaintext, purpose, false, cancellationToken);

    /// <inheritdoc />
    /// <example><code>var original = await encryption.DecryptAsync(encrypted.Value, "shipping.reference.v1");</code></example>
    public Task<Result<string>> DecryptAsync(string ciphertext, string purpose, CancellationToken cancellationToken = default) =>
        this.RunAsync(ciphertext, purpose, true, cancellationToken);

    private async Task<Result<string>> RunAsync(string input, string purpose, bool decrypt, CancellationToken token)
    {
        var started = clock.GetTimestamp();
        var result = await runtime.RunAsync(_ => TransformAsync(runtime.Encryption, input, purpose, decrypt, token), token);
        telemetry.RecordOperation(decrypt ? "decrypt-string" : "encrypt-string", SecretFailure.Code(result), started: started);
        return result;
    }

    private static async Task<Result<string>> TransformAsync(SecretEncryption encryption, string input, string purpose, bool decrypt, CancellationToken token)
    {
        if (encryption == null)
        {
            return SecretFailure.Of<string>("SecretUnsupported");
        }

        if (!encryption.Enabled)
        {
            return SecretFailure.Of<string>("SecretEncryptionDisabled");
        }

        using var entry = LookupChain.Enter("SecretStrings", "transform");
        if (entry == null)
        {
            return SecretFailure.Of<string>("CircularDependency");
        }

        if (input == null || string.IsNullOrWhiteSpace(purpose))
        {
            return SecretFailure.Of<string>("SecretInvalidValue");
        }

        try
        {
            if (purpose.Length > 256 || Utf8.GetByteCount(purpose) > 256 || input.Length > (decrypt ? MaxBase64Length + Prefix.Length : MaxBytes))
            {
                return SecretFailure.Of<string>("SecretTooLarge");
            }

            var size = Utf8.GetByteCount(input);
            if (!decrypt)
            {
                if (size > MaxBytes)
                {
                    return SecretFailure.Of<string>("SecretTooLarge");
                }

                var encrypted = await encryption.TransformStringAsync(input, purpose, null, token);
                return encrypted.IsSuccess ? Result<string>.Success(Prefix + encrypted.Value) : encrypted;
            }

            if (!input.StartsWith(Prefix, StringComparison.Ordinal))
            {
                return SecretFailure.Of<string>("SecretEncryption");
            }

            var encoded = input[Prefix.Length..];
            var bytes = Convert.FromBase64String(encoded);
            var (keyId, header) = EncryptionHelper.ReadKeyedHeader(bytes);
            if (bytes.Length - header - EncryptionHelper.GcmOverhead > MaxBytes)
            {
                return SecretFailure.Of<string>("SecretTooLarge");
            }

            // Reject whitespace and alternate encodings of the final Base64 quantum.
            return Convert.ToBase64String(bytes) == encoded
                ? await encryption.TransformStringAsync(encoded, purpose, keyId, token)
                : SecretFailure.Of<string>("SecretEncryption");
        }
        catch (EncoderFallbackException)
        {
            return SecretFailure.Of<string>("SecretInvalidValue");
        }
        catch (Exception exception) when (exception is FormatException or InvalidDataException)
        {
            return SecretFailure.Of<string>("SecretEncryption");
        }
    }
}
