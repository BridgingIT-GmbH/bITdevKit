// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

/// <summary>Verifies raw-key and rotating-key encryption helpers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~EncryptionHelperTests</code></example>
[UnitTest("Common")]
public sealed class EncryptionHelperTests
{
    /// <summary>Verifies that a new active key can read old strings, byte envelopes, and streams.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~KeyedEncryption_AfterRotation</code></example>
    [Fact]
    public async Task KeyedEncryption_AfterRotation_UsesRecordedKeys()
    {
        const string purpose = "reports";
        const string text = "Private report 📨";
        var oldKey = EncryptionHelper.GenerateAesKey();
        var newKey = EncryptionHelper.GenerateAesKey();
        var original = new DictionaryEncryptionKeyProvider("old", new Dictionary<string, byte[]> { ["old"] = oldKey });
        var rotated = new DictionaryEncryptionKeyProvider("new", new Dictionary<string, byte[]> { ["old"] = oldKey, ["new"] = newKey });
        var current = new DictionaryEncryptionKeyProvider("new", new Dictionary<string, byte[]> { ["new"] = newKey });
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(text));
        using var encryptedStream = new MemoryStream();
        using var destination = new MemoryStream();

        var encryptedText = await EncryptionHelper.EncryptAsync(text, original, purpose);
        await EncryptionHelper.EncryptAsync(source, encryptedStream, original, purpose, maxPayloadBytes: (int)source.Length);
        var newBytes = await EncryptionHelper.EncryptAsync(source.ToArray(), rotated, purpose);
        encryptedStream.Position = 0;
        await EncryptionHelper.DecryptAsync(encryptedStream, destination, rotated, purpose,
            maxPayloadBytes: (int)source.Length);

        (await EncryptionHelper.DecryptAsync(encryptedText, rotated, purpose)).ShouldBe(text);
        (await EncryptionHelper.DecryptAsync(Convert.FromBase64String(encryptedText), rotated, purpose)).ShouldBe(source.ToArray());
        (await EncryptionHelper.DecryptAsync(encryptedStream.ToArray(), rotated, purpose)).ShouldBe(source.ToArray());
        destination.ToArray().ShouldBe(source.ToArray());
        (await EncryptionHelper.DecryptAsync(newBytes, current, purpose)).ShouldBe(source.ToArray());
        await Should.ThrowAsync<InvalidOperationException>(() => EncryptionHelper.DecryptAsync(encryptedText, current, purpose));
    }

    /// <summary>Verifies that changing the stored key ID or the application purpose fails authentication.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~KeyedEncryption_TamperedEnvelope</code></example>
    [Fact]
    public async Task KeyedEncryption_TamperedEnvelope_DoesNotReleasePlaintext()
    {
        var key = EncryptionHelper.GenerateAesKey();
        var provider = new DictionaryEncryptionKeyProvider("old", new Dictionary<string, byte[]> { ["old"] = key, ["new"] = key });
        var envelope = await EncryptionHelper.EncryptAsync("private"u8.ToArray(), provider, "reports");

        await Should.ThrowAsync<System.Security.Cryptography.CryptographicException>(() =>
            EncryptionHelper.DecryptAsync(envelope, provider, "other-purpose"));

        "new"u8.CopyTo(envelope.AsSpan(6));
        using var source = new MemoryStream(envelope);
        using var destination = new MemoryStream();
        await Should.ThrowAsync<System.Security.Cryptography.CryptographicException>(() =>
            EncryptionHelper.DecryptAsync(source, destination, provider, "reports"));

        destination.Length.ShouldBe(0);
    }

    /// <summary>Verifies both stream overloads enforce the plaintext limit before writing output.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~KeyedEncryption_StreamLimit</code></example>
    [Fact]
    public async Task KeyedEncryption_StreamLimit_LeavesDestinationEmpty()
    {
        var provider = new DictionaryEncryptionKeyProvider("key",
            new Dictionary<string, byte[]> { ["key"] = EncryptionHelper.GenerateAesKey() });
        var bytes = "private"u8.ToArray();
        using var source = new MemoryStream(bytes);
        using var destination = new MemoryStream();

        await Should.ThrowAsync<InvalidDataException>(() =>
            EncryptionHelper.EncryptAsync(source, destination, provider, "reports", maxPayloadBytes: bytes.Length - 1));
        using var encrypted = new MemoryStream(await EncryptionHelper.EncryptAsync(bytes, provider, "reports"));
        await Should.ThrowAsync<InvalidDataException>(() =>
            EncryptionHelper.DecryptAsync(encrypted, destination, provider, "reports", maxPayloadBytes: bytes.Length - 1));

        destination.Length.ShouldBe(0);
    }

    [Fact]
    public async Task EncryptAndDecryptAsync_WithString_ShouldRoundtrip()
    {
        // Arrange
        const string source = "secret text";
        var key = EncryptionHelper.GenerateAesKey();

        // Act
        var encrypted = await EncryptionHelper.EncryptAsync(source, key);
        var decrypted = await EncryptionHelper.DecryptAsync(encrypted, key);

        // Assert
        encrypted.ShouldNotBeNull();
        encrypted.ShouldNotBe(source);
        decrypted.ShouldBe(source);
    }

    [Fact]
    public async Task EncryptAndDecryptAsync_WithBytes_ShouldRoundtrip()
    {
        // Arrange
        var source = Encoding.UTF8.GetBytes("secret bytes");
        var key = EncryptionHelper.GenerateAesKey();

        // Act
        var encrypted = await EncryptionHelper.EncryptAsync(source, key);
        var decrypted = await EncryptionHelper.DecryptAsync(encrypted, key);

        // Assert
        encrypted.ShouldNotBeNull();
        encrypted.Length.ShouldBeGreaterThan(source.Length);
        encrypted[..EncryptionHelper.AesBlockSizeBytes].ShouldNotBe(source.Take(EncryptionHelper.AesBlockSizeBytes).ToArray());
        decrypted.ShouldBe(source);
    }

    [Fact]
    public async Task EncryptAndDecryptAsync_WithNullPayloads_ShouldReturnNull()
    {
        // Arrange
        var key = EncryptionHelper.GenerateAesKey();

        // Act
        var encryptedString = await EncryptionHelper.EncryptAsync((string)null, key);
        var decryptedString = await EncryptionHelper.DecryptAsync((string)null, key);
        var encryptedBytes = await EncryptionHelper.EncryptAsync((byte[])null, key);
        var decryptedBytes = await EncryptionHelper.DecryptAsync((byte[])null, key);

        // Assert
        encryptedString.ShouldBeNull();
        decryptedString.ShouldBeNull();
        encryptedBytes.ShouldBeNull();
        decryptedBytes.ShouldBeNull();
    }

    [Fact]
    public async Task DecryptAsync_WithPayloadWithoutCiphertext_ShouldThrow()
    {
        // Arrange
        var key = EncryptionHelper.GenerateAesKey();
        var payload = EncryptionHelper.GenerateAesCbcInitializationVector();

        // Act
        var action = () => EncryptionHelper.DecryptAsync(payload, key);

        // Assert
        await Should.ThrowAsync<InvalidDataException>(action);
    }

    [Fact]
    public async Task CreateAesCbcStreams_ShouldRoundtripBytes()
    {
        // Arrange
        var source = Encoding.UTF8.GetBytes("secret payload");
        var key = EncryptionHelper.GenerateAesKey();
        var iv = EncryptionHelper.GenerateAesCbcInitializationVector();
        await using var encrypted = new MemoryStream();

        // Act
        await using (var encryptor = EncryptionHelper.CreateAesCbcEncryptionStream(encrypted, key, iv))
        {
            await encryptor.WriteAsync(source);
            encryptor.FlushFinalBlock();
        }

        encrypted.Position = 0;
        await using var decrypted = new MemoryStream();
        await using (var decryptor = EncryptionHelper.CreateAesCbcDecryptionStream(encrypted, key, iv))
        {
            await decryptor.CopyToAsync(decrypted);
        }

        // Assert
        decrypted.ToArray().ShouldBe(source);
    }

    [Fact]
    public void GenerateAesKey_WithDefaultSize_ReturnsAes256Key()
    {
        // Act
        var result = EncryptionHelper.GenerateAesKey();

        // Assert
        result.Length.ShouldBe(EncryptionHelper.Aes256KeySizeBytes);
        EncryptionHelper.IsValidAesKey(result).ShouldBeTrue();
    }

    [Fact]
    public void GenerateAesCbcInitializationVector_ReturnsBlockSizedVector()
    {
        // Act
        var result = EncryptionHelper.GenerateAesCbcInitializationVector();

        // Assert
        result.Length.ShouldBe(EncryptionHelper.AesBlockSizeBytes);
        EncryptionHelper.IsValidAesInitializationVector(result).ShouldBeTrue();
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(24, true)]
    [InlineData(32, true)]
    [InlineData(15, false)]
    [InlineData(33, false)]
    public void IsValidAesKeySize_WithKnownSizes_ReturnsExpectedValue(int keySize, bool expected)
    {
        // Act
        var result = EncryptionHelper.IsValidAesKeySize(keySize);

        // Assert
        result.ShouldBe(expected);
    }

    [Fact]
    public void CreateAesCbcEncryptionStream_WithInvalidKey_Throws()
    {
        // Arrange
        using var destination = new MemoryStream();

        // Act
        var action = () => EncryptionHelper.CreateAesCbcEncryptionStream(
            destination,
            [1, 2, 3],
            EncryptionHelper.GenerateAesCbcInitializationVector());

        // Assert
        Should.Throw<ArgumentException>(action)
            .Message.ShouldContain("AES key");
    }

    [Fact]
    public void CreateAesCbcDecryptionStream_WithInvalidInitializationVector_Throws()
    {
        // Arrange
        using var source = new MemoryStream();

        // Act
        var action = () => EncryptionHelper.CreateAesCbcDecryptionStream(
            source,
            EncryptionHelper.GenerateAesKey(),
            [1, 2, 3]);

        // Assert
        Should.Throw<ArgumentException>(action)
            .Message.ShouldContain("initialization vector");
    }
}
