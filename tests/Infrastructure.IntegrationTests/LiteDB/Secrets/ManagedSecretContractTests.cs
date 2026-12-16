// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.Secrets;

using System.Security.Cryptography;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.Storage;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using global::LiteDB;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises the shared managed lifecycle against a disposable native database.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~LiteDB.Secrets.ManagedSecretContractTests</code></example>
[Trait("IntegrationPhase", "06")]
public sealed class ManagedSecretContractTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("bdk-native-secrets-");
    private readonly StorageClock clock = new();

    private string Filename => Path.Combine(this.directory.FullName, "secrets.db");

    /// <summary>Checks that probing cannot create a missing store or repair a missing index.</summary>
    /// <example><code>await tests.CheckHealthAsync_MissingSchema_DoesNotInitializeStorage();</code></example>
    [Fact]
    public async Task CheckHealthAsync_MissingSchema_DoesNotInitializeStorage()
    {
        await using var host = this.Open();
        var sut = host.GetRequiredService<ISecretProvider>();

        (await sut.CheckHealthAsync()).IsFailure.ShouldBeTrue();
        File.Exists(this.Filename).ShouldBeFalse();
        (await host.GetRequiredService<ISecretService>().SetAsync("test", "value")).IsSuccess.ShouldBeTrue();
        (await sut.CheckHealthAsync()).IsSuccess.ShouldBeTrue();

        var feature = Feature(host);
        (await feature.ExecuteNativeAsync(db => db.GetCollection<BsonDocument>("keys_names").DropIndex("PageKey"))).ShouldBeTrue();
        (await sut.CheckHealthAsync()).IsFailure.ShouldBeTrue();
        (await sut.CheckHealthAsync()).IsFailure.ShouldBeTrue();
    }

    /// <summary>Forces a duplicate version identity after the name update to verify native rollback.</summary>
    /// <example><code>await tests.CommitAsync_DuplicateVersion_PreservesNameAndHistory();</code></example>
    [Fact]
    public async Task CommitAsync_DuplicateVersion_PreservesNameAndHistory()
    {
        await using var host = this.Open();
        var service = host.GetRequiredService<ISecretService>();
        var sut = host.GetRequiredService<ManagedSecretStore>().Repository;
        var info = (await service.SetAsync("Shipping", "original")).Value;
        var duplicate = info with { Revision = Guid.NewGuid().ToString("N"), Enabled = false };
        var version = new StoredSecret(duplicate, "replacement"u8.ToArray(), false, null);

        var result = await sut.CommitAsync(duplicate, info.Revision, version, 1, default);

        result.IsFailure.ShouldBeTrue();
        (await service.GetInfoAsync("SHIPPING")).Value.ShouldBe(info);
        (await service.ListVersionsAsync("shipping")).Value.Items.Single().Version.ShouldBe("1");
        (await host.GetRequiredService<ISecretProvider>().GetAsync("shipping")).Value.Reveal().ShouldBe("original");
    }

    /// <summary>Rejects both a stale byte comparison and a changed name revision during migration.</summary>
    /// <example><code>await tests.ReplacePayloadAsync_ConcurrentRotationOrDeletion_RejectsStaleWrite();</code></example>
    [Fact]
    public async Task ReplacePayloadAsync_ConcurrentRotationOrDeletion_RejectsStaleWrite()
    {
        var keys = new Dictionary<string, byte[]> { ["active"] = RandomNumberGenerator.GetBytes(32) };
        await using var host = this.Open(db => db.WithEncryption(true, "active", keys));
        var service = host.GetRequiredService<ISecretService>();
        var store = host.GetRequiredService<ManagedSecretStore>();
        var sut = store.Repository;
        var bytes = new byte[] { 0, 0xff, 1, 0xc3, 0 };
        (await service.SetAsync("Shipping", bytes)).IsSuccess.ShouldBeTrue();
        var original = (await sut.ReadBatchAsync(null, 1, default)).Value.Items.Single();
        var value = (await store.Encryption.UnprotectAsync(original)).Value;
        var rotated = (await store.Encryption.ProtectAsync(value)).Value;

        (await sut.ReplacePayloadAsync(original, rotated, default)).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await sut.ReplacePayloadAsync(original, rotated, default)).ShouldBe("SecretConflict");
        (await service.DeleteAsync("Shipping")).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await sut.ReplacePayloadAsync(rotated, original, default)).ShouldBe("SecretConflict");

        (await service.RecoverAsync("Shipping")).Value.Version.ShouldBe("1");
        (await host.GetRequiredService<ISecretProvider>().GetBinaryAsync("shipping")).Value.Reveal().ShouldBe(bytes);
        (await sut.ReadAsync("SHIPPING", null, default)).Value.GetPayload().ShouldBe(rotated.GetPayload());
    }

    /// <summary>Checks ordinal prefix boundaries, exclusive cursors, history paging and expiry.</summary>
    /// <example><code>await tests.ListAsync_MixedCaseAndDeletedNames_SeeksOnlyMatchingMetadata();</code></example>
    [Fact]
    public async Task ListAsync_MixedCaseAndDeletedNames_SeeksOnlyMatchingMetadata()
    {
        await using var host = this.Open(db => db.WithVersionLimit(2));
        var sut = host.GetRequiredService<ISecretService>();
        var repository = (LiteDbSecretsProvider)host.GetRequiredService<ManagedSecretStore>().Repository;
        foreach (var name in new[] { "Ship", "Ship--A", "ship-B", "Shipping", "Ship初", "Other" })
        {
            (await sut.SetAsync(name, "value", expiresAt: this.clock.Now.AddHours(1))).IsSuccess.ShouldBeTrue();
        }

        (await sut.DeleteAsync("ship-B")).IsSuccess.ShouldBeTrue();
        var first = (await sut.ListAsync(new("ship", 2))).Value;
        first.Items.Select(x => x.Name).ShouldBe(["Ship", "Ship--A"]);
        var second = (await sut.ListAsync(new("SHIP", 2, first.ContinuationToken))).Value;
        second.Items.Select(x => x.Name).ShouldBe(["Shipping", "Ship初"]);
        second.ContinuationToken.ShouldBeNull();
        SecretFailure.Code(await sut.ListAsync(new("other", 2, first.ContinuationToken))).ShouldBe("SecretInvalidCursor");
        SecretFailure.Code(await sut.ListDeletedAsync(new("ship", 2, first.ContinuationToken))).ShouldBe("SecretInvalidCursor");
        SecretFailure.Code(await sut.ListAsync(new("ship", 2, "broken"))).ShouldBe("SecretInvalidCursor");
        (await repository.ListExpiringAsync(this.clock.Now, this.clock.Now.AddHours(2), 10)).Value.Items.Count.ShouldBe(5);

        (await sut.SetAsync("ship", "two")).IsSuccess.ShouldBeTrue();
        (await sut.SetAsync("ship", "three", expiresAt: this.clock.Now.AddSeconds(1))).IsSuccess.ShouldBeTrue();
        var latest = (await sut.ListVersionsAsync("ship", new(PageSize: 1))).Value;
        latest.Items.Single().Version.ShouldBe("3");
        var prior = await sut.ListVersionsAsync("SHIP", new(PageSize: 1, ContinuationToken: latest.ContinuationToken));
        prior.Value.Items.Single().Version.ShouldBe("2");
        prior.Value.ContinuationToken.ShouldBeNull();
        this.clock.Now = this.clock.Now.AddSeconds(1);
        SecretFailure.Code(await host.GetRequiredService<ISecretProvider>().GetAsync("Ship")).ShouldBe("SecretExpired");
    }

    /// <summary>Confirms tied recovery deadlines use the identity as a tiebreaker and respect the batch size.</summary>
    /// <example><code>await tests.SweepAsync_TiedDeadlines_RemovesOnlyTheRequestedBatch();</code></example>
    [Fact]
    public async Task SweepAsync_TiedDeadlines_RemovesOnlyTheRequestedBatch()
    {
        await using var host = this.Open();
        var service = host.GetRequiredService<ISecretService>();
        var sut = host.GetRequiredService<ManagedSecretStore>().Repository;
        foreach (var name in new[] { "one", "two", "three" })
        {
            (await service.SetAsync(name, "first")).IsSuccess.ShouldBeTrue();
            (await service.SetAsync(name, "second")).IsSuccess.ShouldBeTrue();
            (await service.DeleteAsync(name)).IsSuccess.ShouldBeTrue();
        }

        this.clock.Now = this.clock.Now.AddDays(7);
        var before = await sut.SweepAsync(this.clock.Now.AddTicks(-1), 2, default);
        var first = await sut.SweepAsync(this.clock.Now, 2, default);

        before.Value.RemovedNames.ShouldBe(0);
        first.Value.ShouldBe(new SecretSweep(2, 4, 0));
        (await service.ListDeletedAsync()).Value.Items.Single().Name.ShouldBe("three");
        (await sut.SweepAsync(this.clock.Now, 2, default)).Value.ShouldBe(new SecretSweep(1, 2, 0));
        (await Feature(host).InspectAsync(db => db.GetCollection<BsonDocument>("keys_versions").Count())).ShouldBe(0);
    }

    /// <summary>Deletes only the files created by this test.</summary>
    /// <example><code>tests.Dispose();</code></example>
    public void Dispose() => this.directory.Delete(true);

    private ServiceProvider Open(Action<LiteDbSecretsBuilder> configure = null)
    {
        LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(this.clock);
        services.AddLiteDbDatabase("native", options => options.ConnectionString = this.Filename);
        services.AddSecrets(s => s.WithLiteDb(db =>
        {
            db.DatabaseName = "native";
            db.CollectionPrefix = "keys";
            configure?.Invoke(db);
        }).WithCache(cache => cache.Enabled(false)).AllowSecretOperations());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static LiteDbFeatureDatabase Feature(IServiceProvider host) =>
        new(host.GetRequiredService<IServiceScopeFactory>(), new() { DatabaseName = "native", CollectionPrefix = "keys" });
}
