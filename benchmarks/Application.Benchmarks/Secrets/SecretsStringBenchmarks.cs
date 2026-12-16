// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Benchmarks.Secrets;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Common;

/// <summary>Measures application-owned string encryption and decryption through the configured Secrets service.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*SecretsStringBenchmarks*'</code></example>
[MemoryDiagnoser]
public class SecretsStringBenchmarks : SecretsBenchmark
{
    private const string Purpose = "shipping.reference.v1";
    private ISecretEncryptionService encryption;
    private string plaintext;
    private string ciphertext;

    /// <summary>Gets or sets how the service obtains the master key for each operation.</summary>
    /// <example><code>benchmark.Protection = SecretsProtection.Certificate;</code></example>
    [Params(SecretsProtection.MasterKey, SecretsProtection.Certificate)]
    public SecretsProtection Protection { get; set; }

    /// <summary>Gets or sets the UTF-8 length of the ASCII plaintext.</summary>
    /// <example><code>benchmark.Bytes = 4096;</code></example>
    [Params(64, 4096)]
    public int Bytes { get; set; }

    /// <summary>Provisions any wrapped key and verifies a round trip before measuring either direction.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        await this.OpenAsync(this.Protection);
        this.encryption = this.Resolve<ISecretEncryptionService>();
        this.plaintext = new string('x', this.Bytes);
        this.ciphertext = Require(await this.encryption.EncryptAsync(this.plaintext, Purpose));
        if (this.ciphertext == this.plaintext || Require(await this.encryption.DecryptAsync(this.ciphertext, Purpose)) != this.plaintext)
        {
            throw new InvalidOperationException("String encryption round trip failed.");
        }
    }

    /// <summary>Encrypts one string and includes encoding the returned ciphertext.</summary>
    /// <example><code>var length = await benchmark.EncryptAsync();</code></example>
    [Benchmark]
    public async Task<int> EncryptAsync() => Require(await this.encryption.EncryptAsync(this.plaintext, Purpose)).Length;

    /// <summary>Authenticates and decrypts one previously encrypted string.</summary>
    /// <example><code>var length = await benchmark.DecryptAsync();</code></example>
    [Benchmark]
    public async Task<int> DecryptAsync() => Require(await this.encryption.DecryptAsync(this.ciphertext, Purpose)).Length;
}
