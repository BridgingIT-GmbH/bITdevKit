// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Benchmarks.Secrets;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Common;

/// <summary>Measures appending a version and removing the oldest retained version in the same commit.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*SecretsWriteBenchmarks*'</code></example>
[MemoryDiagnoser]
public class SecretsWriteBenchmarks : SecretsBenchmark
{
    private const string Name = "shipping-password";
    private readonly string[] values = [new('a', 64), new('b', 64)];
    private ISecretService service;
    private int index;

    /// <summary>Gets or sets the protection applied to every new version.</summary>
    /// <example><code>benchmark.Protection = SecretsProtection.Certificate;</code></example>
    [ParamsAllValues]
    public SecretsProtection Protection { get; set; }

    /// <summary>Fills the version window, exercises pruning and checks the retained protection mode.</summary>
    /// <example><code>await benchmark.SetupAsync();</code></example>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        await this.OpenAsync(this.Protection);
        this.service = this.Resolve<ISecretService>();
        for (var i = 0; i <= VersionLimit; i++)
        {
            await this.AppendVersionAsync();
        }

        var summary = Require(await this.service.GetEncryptionSummaryAsync());
        var plaintext = this.Protection == SecretsProtection.Plaintext ? VersionLimit : 0;
        if (summary.Plaintext != plaintext || summary.ByKey.Values.Sum() != VersionLimit - plaintext)
        {
            throw new InvalidOperationException("Stored versions do not match the requested protection or history limit.");
        }
    }

    /// <summary>Replaces a credential with a different preallocated 64-byte value.</summary>
    /// <example><code>var version = await benchmark.AppendVersionAsync();</code></example>
    [Benchmark]
    public async Task<string> AppendVersionAsync()
    {
        this.index = 1 - this.index;
        return Require(await this.service.SetAsync(Name, this.values[this.index])).Version;
    }
}
