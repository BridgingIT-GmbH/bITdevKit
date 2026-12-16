// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Benchmarks.Secrets;

using System.Security.Cryptography;
using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Common;

/// <summary>Measures complete consumer reads, including text decoding and binary ownership copies.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*SecretsReadBenchmarks*'</code></example>
[MemoryDiagnoser]
public class SecretsReadBenchmarks : SecretsBenchmark
{
    private const string TextName = "shipping-password";
    private const string BinaryName = "shipping-binary";
    private ISecretProvider provider;

    /// <summary>Gets or sets the storage protection applied before the first read.</summary>
    /// <example><code>benchmark.Protection = SecretsProtection.MasterKey;</code></example>
    [ParamsAllValues]
    public SecretsProtection Protection { get; set; }

    /// <summary>Gets or sets whether reads use a preloaded value in the local Secrets cache.</summary>
    /// <example><code>benchmark.Cached = true;</code></example>
    [Params(false, true)]
    public bool Cached { get; set; }

    /// <summary>Seeds synthetic values and verifies the returned contents and cache state before timing.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        await this.OpenAsync(this.Protection, this.Cached);
        var service = this.Resolve<ISecretService>();
        this.provider = this.Resolve<ISecretProvider>();
        var text = new string('a', 64);
        var binary = RandomNumberGenerator.GetBytes(4096);
        Require(await service.SetAsync(TextName, text));
        Require(await service.SetAsync(BinaryName, binary));

        var actualText = Require(await this.provider.GetAsync(TextName)).Reveal();
        var actualBinary = Require(await this.provider.GetBinaryAsync(BinaryName)).Reveal();
        var keys = this.Resolve<SecretStatusProvider>().GetStatus().Keys;
        if (actualText != text || !actualBinary.AsSpan().SequenceEqual(binary) ||
            keys.Count != 2 || keys.Any(key => key.Cached != this.Cached))
        {
            throw new InvalidOperationException("The read fixture returned unexpected contents or cache state.");
        }
    }

    /// <summary>Reads and reveals a 64-byte ASCII credential.</summary>
    /// <example><code>var length = await benchmark.ReadTextAsync();</code></example>
    [Benchmark]
    public async Task<int> ReadTextAsync() => Require(await this.provider.GetAsync(TextName)).Reveal().Length;

    /// <summary>Reads a 4 KiB binary secret and obtains a caller-owned copy.</summary>
    /// <example><code>var length = await benchmark.ReadBinaryAsync();</code></example>
    [Benchmark]
    public async Task<int> ReadBinaryAsync() => Require(await this.provider.GetBinaryAsync(BinaryName)).Reveal().Length;
}
