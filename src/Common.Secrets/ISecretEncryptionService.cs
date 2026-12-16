namespace BridgingIT.DevKit.Common;

/// <summary>Protects application-owned strings with the selected store's keys, without creating named secrets.</summary>
/// <example><code>var result = await encryption.EncryptAsync(reference, "shipping.reference.v1");</code></example>
public interface ISecretEncryptionService
{
    /// <summary>Encrypts up to 1 MiB of UTF-8 text with a stable, nonempty purpose of at most 256 UTF-8 bytes.</summary>
    /// <example><code>var encrypted = await encryption.EncryptAsync(reference, "shipping.reference.v1", token);</code></example>
    Task<Result<string>> EncryptAsync(string plaintext, string purpose, CancellationToken cancellationToken = default);

    /// <summary>Authenticates and decrypts a complete envelope using the exact purpose used to encrypt it.</summary>
    /// <example><code>var original = await encryption.DecryptAsync(encrypted.Value, "shipping.reference.v1", token);</code></example>
    Task<Result<string>> DecryptAsync(string ciphertext, string purpose, CancellationToken cancellationToken = default);
}
