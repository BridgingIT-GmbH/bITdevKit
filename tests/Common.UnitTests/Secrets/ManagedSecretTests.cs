namespace BridgingIT.DevKit.Common.UnitTests.Secrets;

using System.Security.Cryptography;
using System.Text;
using BridgingIT.DevKit.Common.UnitTests.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Checks the database-independent encryption and managed version policy.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ManagedSecretTests</code></example>
[Trait("IntegrationPhase", "06")]
public sealed class ManagedSecretTests
{
    /// <summary>Separates development placeholders from malformed key sets, including when encryption is explicitly enabled.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~KeyConfiguration_Reads</code></example>
    [Theory]
    [InlineData(null, false, true)]
    [InlineData(null, true, false)]
    [InlineData("", false, true)]
    [InlineData("", true, false)]
    [InlineData("invalid", false, false)]
    [InlineData("invalid", true, false)]
    public async Task KeyConfiguration_ReadsDevelopmentPlaceholdersAndRejectsBadMaterial(string key, bool requireEncryption, bool valid)
    {
        var settings = new ConfigurationManager();
        if (key != null)
        {
            settings["Secrets:Encryption:ActiveKeyId"] = "active";
            settings["Secrets:Encryption:Keys:active"] = key;
        }

        settings["Secrets:Encryption:Enabled"] = requireEncryption ? "true" : null;
        await using var host = IntegrationTestHost.BuildHost(_ => { });
        var sut = new SecretEncryption(host.Services, new TestBuilder(settings).WithEncryption().Options, "store");

        var result = await sut.ProtectAsync(SecretRecord.FromText("name", "text"));

        result.IsSuccess.ShouldBe(valid);
        sut.Enabled.ShouldBeFalse();
    }

    /// <summary>Binds encrypted envelope authentication to all immutable version fields.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ProtectedMetadata_Changed</code></example>
    [Fact]
    public async Task ProtectedMetadata_Changed_RejectsSubstitution()
    {
        await using var host = IntegrationTestHost.BuildHost(_ => { });
        var key = RandomNumberGenerator.GetBytes(32);
        var settings = new ConfigurationManager
        {
            ["Secrets:Encryption:ActiveKeyId"] = "old", ["Secrets:Encryption:Keys:old"] = "invalid"
        };
        var options = new TestBuilder(settings).WithEncryption(true, "active", new Dictionary<string, byte[]> { ["active"] = key }).WithEncryption().Options;
        var sut = new SecretEncryption(host.Services, options, "store");
        var info = new SecretInfo("key", "1", ContentType: "text/plain");
        var read = await sut.ProtectAsync(new SecretRecord(info, "secret"u8.ToArray()));
        var stored = read.Value;
        var payload = stored.GetPayload();

        stored.Encrypted.ShouldBeTrue();
        stored.KeyId.ShouldBe("active");
        Encoding.UTF8.GetString(payload).ShouldNotContain("secret");
        (await sut.UnprotectAsync(stored)).Value.Reveal().ShouldBe("secret"u8.ToArray());
        var wrongStore = new SecretEncryption(host.Services, options, "other");
        (await wrongStore.UnprotectAsync(stored)).IsFailure.ShouldBeTrue();
        foreach (var changed in new[]
        {
            info with { Name = "other" }, info with { Version = "2" }, info with { IsSecret = false },
            info with { IsBinary = true }, info with { ContentType = "text/csv" }
        })
        {
            var tampered = new StoredSecret(changed, payload, true, stored.KeyId);
            SecretFailure.Code(await sut.UnprotectAsync(tampered)).ShouldBe("SecretEncryption");
        }

        payload[^1] ^= 1;
        (await sut.UnprotectAsync(new(info, payload, true, stored.KeyId))).IsFailure.ShouldBeTrue();
    }

    /// <summary>Retries a migration with a missing historical key without changing logical versions.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Migration_Retry</code></example>
    [Fact]
    public async Task Migration_Retry_ProtectsEveryVersionAndPreservesCurrentKey()
    {
        var firstKey = RandomNumberGenerator.GetBytes(32);
        var secondKey = RandomNumberGenerator.GetBytes(32);
        var repository = Substitute.For<IManagedSecretRepository>();
        repository.CheckReady().Returns(Result.Success());
        var entries = new List<StoredSecret>();
        repository.ReadBatchAsync(null, 100, Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult(Result<StoredSecretPage>.Success(new(entries.ToArray()))));
        repository.ReplacePayloadAsync(Arg.Any<StoredSecret>(), Arg.Any<StoredSecret>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                entries[entries.IndexOf(call.ArgAt<StoredSecret>(0))] = call.ArgAt<StoredSecret>(1);
                return Task.FromResult(Result.Success());
            });
        await using var first = CreateHost(new() { ["b"] = secondKey });
        var old = new SecretEncryption(first.Services, new TestBuilder().WithEncryption(true, "a",
            new Dictionary<string, byte[]> { ["a"] = firstKey }).Options, "Custom/store");
        var active = first.Services.GetRequiredService<ManagedSecretStore>().Encryption;
        var bytes = "sentinel"u8.ToArray();
        entries.Add(new(new("name", "1"), bytes, false, null));
        entries.Add((await old.ProtectAsync(new(new("name", "2", DeletedAt: first.Clock.GetUtcNow()), bytes))).Value);
        entries.Add((await active.ProtectAsync(new(new("name", "3"), bytes))).Value);
        var sut = first.Services.GetRequiredService<ISecretService>();

        (await active.UnprotectAsync(entries[0])).IsFailure.ShouldBeTrue();
        var report = (await sut.ReEncryptAllAsync()).Value;

        report.Migrated.ShouldBe(1);
        report.Failed.ShouldBe(1);
        report.Skipped.ShouldBe(1);
        report.FailureReasons["name"].ShouldBe("SecretEncryption");
        entries[1].KeyId.ShouldBe("a");
        await using var second = CreateHost(new() { ["a"] = firstKey, ["b"] = secondKey });
        var retry = second.Services.GetRequiredService<ISecretService>();
        var next = (await retry.ReEncryptAllAsync()).Value;
        next.Migrated.ShouldBe(1);
        next.Failed.ShouldBe(0);
        next.Skipped.ShouldBe(2);
        (await retry.ReEncryptAllAsync()).Value.Skipped.ShouldBe(3);
        entries.Select(item => item.Info.Version).ShouldBe(["1", "2", "3"]);
        entries.All(item => item.KeyId == "b").ShouldBeTrue();

        IntegrationTestHost CreateHost(Dictionary<string, byte[]> keys) => IntegrationTestHost.BuildHost(services =>
        {
            services.AddSecrets(s => s.WithManagedStore("Custom", _ => repository,
                new TestBuilder().WithEncryption(true, "b", keys).Options, "store").AllowSecretOperations());
        });
    }

    /// <summary>Requires the gate even before returning an already cached value.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Gate_Closes</code></example>
    [Fact]
    public async Task Gate_ClosesWithWarmCache_BlocksReadsAndWritesAndHealth()
    {
        var repository = Substitute.For<IManagedSecretRepository>();
        var ready = true;
        repository.CheckReady().Returns(_ => ready ? Result.Success() : SecretFailure.Of("SecretsNotReady"));
        repository.ReadAsync("KEY", null, Arg.Any<CancellationToken>()).Returns(Task.FromResult(Result<StoredSecret>.Success(
            new(new("key", "1"), "text"u8.ToArray(), false, null))));
        await using var host = IntegrationTestHost.BuildHost(services =>
            services.AddSecrets(s => s.WithManagedStore("Custom", _ => repository, new(), "store").AllowSecretOperations()));
        var sut = host.Services.GetRequiredService<ISecretProvider>();
        var service = host.Services.GetRequiredService<ISecretService>();
        (await sut.GetAsync("key")).IsSuccess.ShouldBeTrue();

        ready = false;
        SecretFailure.Code(await sut.GetAsync("key")).ShouldBe("SecretsNotReady");
        SecretFailure.Code(await service.RefreshAsync("key")).ShouldBe("SecretsNotReady");
        SecretFailure.Code(await service.GetInfoAsync("key")).ShouldBe("SecretsNotReady");
        SecretFailure.Code(await service.SetAsync("key", "new")).ShouldBe("SecretsNotReady");
        SecretFailure.Code(await service.ReEncryptAllAsync()).ShouldBe("SecretsNotReady");
        SecretFailure.Code(await sut.CheckHealthAsync()).ShouldBe("SecretsNotReady");

        await repository.Received(1).ReadAsync("KEY", null, Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs().CheckHealthAsync(default);
        await repository.DidNotReceiveWithAnyArgs().GetInfoAsync(default, default);
        await repository.DidNotReceiveWithAnyArgs().CommitAsync(default, default, default, default, default);
    }

    /// <summary>Starts independently of public writes and resumes only after a local ready signal.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Retention_Waits</code></example>
    [Fact]
    public async Task Retention_WaitsForReadinessAndStopsAtBatchLimit()
    {
        var repository = Substitute.For<IManagedSecretRepository>();
        var ready = false;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var swept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = 0;
        repository.CheckReady().Returns(_ =>
        {
            waiting.TrySetResult();
            return Volatile.Read(ref ready) ? Result.Success() : SecretFailure.Of("SecretsNotReady");
        });
        repository.SweepAsync(Arg.Any<DateTimeOffset>(), 3, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref batches) == 2)
            {
                swept.TrySetResult();
            }

            return Task.FromResult(Result<SecretSweep>.Success(new(3, 10, 0)));
        });
        var options = new TestBuilder().WithRetention(TimeSpan.FromDays(7), batchSize: 3, maxBatches: 2);
        await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s =>
            s.WithManagedStore("Custom", _ => repository, options.Options, "store")));
        var sut = host.Services.GetRequiredService<SecretsRetentionWorker>();

        await sut.StartAsync(CancellationToken.None);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        batches.ShouldBe(0);
        Volatile.Write(ref ready, true);
        host.Services.GetRequiredService<SecretChanges>().NotifyReady();
        await swept.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None);

        batches.ShouldBe(2);
        host.Services.GetRequiredService<ISecretService>().AllowSecretOperations.ShouldBeFalse();
    }

    private sealed class TestBuilder(IConfiguration configuration = null) : ManagedSecretsBuilder<TestBuilder>(configuration);
}
