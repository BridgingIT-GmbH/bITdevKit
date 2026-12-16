// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

/// <summary>Qualifies managed secret storage against all supported relational engines.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~RelationalSecrets</code></example>
public abstract partial class RelationalSecretsTests
{
    /// <summary>Checks atomic concurrent seeding, write authorization and reserved names across restarts.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ConcurrentSeeders</code></example>
    [Fact]
    public async Task ConcurrentSeeders_WritesDisabled_CreateOneInitialVersionAndPreserveReplacements()
    {
        // Arrange
        static void Configure(EntityFrameworkSecretsBuilder ef) => ef.WithSeeds(seeds =>
            seeds.Add("ApiKey", "initial").Add("key-id", "demo", isSecret: false).Add("file", new byte[] { 0, 255 }));
        var nodes = await Task.WhenAll(this.StartAsync(Configure, false), this.StartAsync(Configure, false));
        await using var first = nodes[0];
        await using var second = nodes[1];

        // Act
        (await first.Provider.GetAsync("apikey")).Value.Reveal().ShouldBe("initial");
        (await first.Provider.GetAsync("key-id")).Value.GetDisplayValue().ShouldBe("demo");
        (await second.Provider.GetBinaryAsync("file")).Value.Reveal().ShouldBe(new byte[] { 0, 255 });
        (await second.Service.SetAsync("ApiKey", "denied")).IsFailure.ShouldBeTrue();
        (await first.Service.ListVersionsAsync("ApiKey")).Value.Items.Count.ShouldBe(1);
        await using var editor = await this.StartAsync();
        (await editor.Service.SetAsync("ApiKey", "replacement")).IsSuccess.ShouldBeTrue();
        (await editor.Service.DeleteAsync("file")).IsSuccess.ShouldBeTrue();

        // Assert
        await using var sut = await this.StartAsync(Configure, false);
        (await sut.Provider.GetAsync("APIKEY")).Value.Reveal().ShouldBe("replacement");
        (await sut.Service.ListVersionsAsync("ApiKey")).Value.Items.Count.ShouldBe(2);
        (await sut.Service.ListDeletedAsync()).Value.Items.Single().Name.ShouldBe("file");
        (await sut.Provider.GetBinaryAsync("file")).IsFailure.ShouldBeTrue();
    }

    /// <summary>Checks bounded version history, restore, revision conflicts and metadata-only paging.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RetainedVersions</code></example>
    [Fact]
    public async Task RetainedVersions_RestoreAndConcurrentEdits_KeepOneCurrentVersion()
    {
        // Arrange
        await using var sut = await this.StartAsync();
        for (var index = 1; index <= 6; index++)
        {
            var result = await sut.Service.SetAsync("Shipping-key", $"value-{index}", isSecret: index != 3);
            result.IsSuccess.ShouldBeTrue(SecretFailure.Code(result));
        }

        // Act
        sut.Traffic.Reads.Clear();
        var history = await sut.Service.ListVersionsAsync("shipping-KEY");
        history.IsSuccess.ShouldBeTrue(SecretFailure.Code(history));
        history.Value.Items.Select(x => x.Version).ShouldBe(["6", "5", "4", "3", "2"]);
        sut.Traffic.Reads.Single().ShouldNotContain("Payload");
        (await sut.Service.RestoreVersionAsync("shipping-key", "1")).IsFailure.ShouldBeTrue();
        var restored = await sut.Service.RestoreVersionAsync("shipping-key", "3");
        restored.Value.Version.ShouldBe("7");
        restored.Value.IsSecret.ShouldBeFalse();
        (await sut.Provider.GetAsync("shipping-key")).Value.GetDisplayValue().ShouldBe("value-3");
        await using var other = await this.StartAsync();
        var expected = restored.Value.Revision;
        var edits = await Task.WhenAll(
            sut.Service.SetAsync("shipping-key", "local", expectedRevision: expected),
            other.Service.SetAsync("shipping-key", "remote", expectedRevision: expected));

        // Assert
        edits.Count(x => x.IsSuccess).ShouldBe(1);
        SecretFailure.Code(edits.Single(x => x.IsFailure)).ShouldBe("SecretConflict");
        var current = (await sut.Service.ListVersionsAsync("shipping-key")).Value.Items;
        current.Count.ShouldBe(5);
        current.Single(x => x.IsCurrent).Version.ShouldBe("8");
        (await sut.Provider.GetDisplayValueAsync("shipping-key", "7")).IsFailure.ShouldBeTrue();
        (await sut.Service.DisableAsync("shipping-key")).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await sut.Provider.GetAsync("shipping-key")).ShouldBe("SecretDisabled");
    }

    /// <summary>Ensures prefix paging seeks in normalized order and refuses a token from another query.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MetadataPages</code></example>
    [Fact]
    public async Task MetadataPages_FilteredContinuation_ExcludePayloadsAndRejectScopeChanges()
    {
        // Arrange
        await using var sut = await this.StartAsync(ef => ef.WithSeeds(seeds => seeds
            .Add("shipping-b", "b").Add("billing-c", "c").Add("Shipping-A", "a").Add("shipping-z", "z")));
        sut.Traffic.Reads.Clear();

        // Act
        var first = (await sut.Service.ListAsync(new("Shipping-", 2))).Value;
        first.Items.Select(x => x.Name).ShouldBe(["Shipping-A", "shipping-b"]);
        first.ContinuationToken.ShouldNotBeNull();
        var next = (await sut.Service.ListAsync(new("SHIPPING-", 2, first.ContinuationToken))).Value;
        var cursor = JsonNode.Parse(Base64UrlHelper.Decode(first.ContinuationToken));
        cursor["Position"] = "BILLING-C";
        var outsidePrefix = Base64UrlHelper.Encode(Encoding.UTF8.GetBytes(cursor.ToJsonString()));
        var invalid = await sut.Service.ListAsync(new("shipping-", 2, outsidePrefix));

        // Assert
        next.Items.Single().Name.ShouldBe("shipping-z");
        next.ContinuationToken.ShouldBeNull();
        SecretFailure.Code(invalid).ShouldBe("SecretInvalidCursor");
        sut.Traffic.Reads.Count.ShouldBe(2);
        sut.Traffic.Reads.Last().ShouldNotContain("OFFSET");
        SecretFailure.Code(await sut.Service.ListAsync(new("other", 2, first.ContinuationToken))).ShouldBe("SecretInvalidCursor");
        SecretFailure.Code(await sut.Service.ListDeletedAsync(new("Shipping-", 2, first.ContinuationToken))).ShouldBe("SecretInvalidCursor");
        (await sut.Service.GetEncryptionSummaryAsync()).Value.Plaintext.ShouldBe(4);
        (await sut.Provider.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        sut.Traffic.Reads.ShouldAllBe(sql => !sql.Contains("Payload"));
    }

    /// <summary>Checks exact recovery cutoffs, preserved metadata, competing cleanup and name reuse.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RecoveryDeadline</code></example>
    [Fact]
    public async Task RecoveryDeadline_TwoConcurrentSweeps_RemoveOneNameAndAllVersions()
    {
        // Arrange
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        static void PauseCleanup(EntityFrameworkSecretsBuilder ef) =>
            ef.WithRetention(TimeSpan.FromDays(7), interval: TimeSpan.FromDays(21));
        await using var sut = await this.StartAsync(PauseCleanup, clock: clock);
        await using var other = await this.StartAsync(PauseCleanup, clock: clock, writes: false);
        for (var i = 0; i < 5; i++)
        {
            (await sut.Service.SetAsync("reserved", $"value-{i}")).IsSuccess.ShouldBeTrue();
        }

        (await sut.Service.DisableAsync("reserved")).IsSuccess.ShouldBeTrue();
        var deleted = (await sut.Service.DeleteAsync("reserved")).Value;
        deleted.RecoverUntil.ShouldBe(clock.GetUtcNow().AddDays(7));
        (await sut.Service.SetAsync("reserved", "rejected")).IsFailure.ShouldBeTrue();
        (await sut.Service.ListAsync()).Value.Items.ShouldBeEmpty();
        clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromTicks(1));
        var recovered = (await sut.Service.RecoverAsync("RESERVED")).Value;
        recovered.Enabled.ShouldBeFalse();
        recovered.Version.ShouldBe("5");
        (await sut.Service.ListVersionsAsync("reserved")).Value.Items.Count.ShouldBe(5);

        // Act
        (await sut.Service.DeleteAsync("reserved")).IsSuccess.ShouldBeTrue();
        clock.Advance(TimeSpan.FromDays(7));
        SecretFailure.Code(await sut.Service.RecoverAsync("reserved")).ShouldBe("SecretRecoveryExpired");
        var sweeps = await Task.WhenAll(sut.Repository.SweepAsync(clock.GetUtcNow(), 100, default),
            other.Repository.SweepAsync(clock.GetUtcNow(), 100, default));

        // Assert
        sweeps.ShouldAllBe(result => result.IsSuccess);
        sweeps.Sum(result => result.Value.RemovedNames).ShouldBe(1);
        sweeps.Sum(result => result.Value.RemovedVersions).ShouldBe(5);
        await using var db = this.OpenDatabase();
        (await db.SecretVersions.AnyAsync()).ShouldBeFalse();
        (await sut.Service.SetAsync("reserved", "new")).Value.Version.ShouldBe("1");
    }

    /// <summary>Verifies mixed key migration, retry, binary fidelity and preservation of historical versions.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~KeyRotation</code></example>
    [Fact]
    public async Task KeyRotation_HistoricalKeyUnavailable_RetriesWithoutChangingLogicalVersions()
    {
        // Arrange
        var keys = new Dictionary<string, byte[]> { ["a"] = new byte[32], ["b"] = Enumerable.Repeat((byte)2, 32).ToArray() };
        var current = new Dictionary<string, byte[]> { ["b"] = keys["b"] };
        var expires = DateTimeOffset.UtcNow.AddDays(3);
        var bytes = new byte[] { 0, 1, 255, 195, 40 };
        await using (var plain = await this.StartAsync())
        {
            (await plain.Service.SetAsync("key", "  text  ", isSecret: false)).IsSuccess.ShouldBeTrue();
        }

        await using (var a = await this.StartAsync(ef => ef.WithEncryption(true, "a", keys)))
        {
            (await a.Service.SetAsync("key", bytes, expiresAt: expires)).IsSuccess.ShouldBeTrue();
        }

        // Act
        await using (var b = await this.StartAsync(ef => ef.WithEncryption(true, "b", current)))
        {
            (await b.Service.SetAsync("second", "sensitive")).IsSuccess.ShouldBeTrue();
            (await b.Service.DeleteAsync("second")).IsSuccess.ShouldBeTrue();
            var counts = (await b.Service.GetEncryptionSummaryAsync()).Value;
            counts.Plaintext.ShouldBe(1);
            counts.ByKey["a"].ShouldBe(1);
            counts.ByKey["b"].ShouldBe(1);
            (await b.Provider.GetBinaryAsync("key")).IsFailure.ShouldBeTrue();
            var partial = (await b.Service.ReEncryptAllAsync()).Value;
            (partial.Migrated, partial.Skipped, partial.Failed).ShouldBe((1, 1, 1));
        }

        // Assert
        await using var sut = await this.StartAsync(ef => ef.WithEncryption(true, "b", keys).WithRetention(TimeSpan.FromDays(7), batchSize: 1));
        var result = (await sut.Service.ReEncryptAllAsync()).Value;
        (result.Migrated, result.Skipped, result.Failed).ShouldBe((1, 2, 0));
        (await sut.Service.ReEncryptAllAsync()).Value.Skipped.ShouldBe(3);
        var binary = (await sut.Provider.GetBinaryAsync("KEY")).Value;
        binary.Reveal().ShouldBe(bytes);
        binary.Info.ExpiresAt.ShouldBe(expires);
        binary.Info.Version.ShouldBe("2");
        (await sut.Service.GetEncryptionSummaryAsync()).Value.ByKey["b"].ShouldBe(3);
        await using var restarted = await this.StartAsync(ef => ef.WithEncryption(true, "b", current));
        (await restarted.Service.RestoreVersionAsync("key", "1")).Value.IsSecret.ShouldBeFalse();
        (await restarted.Provider.GetAsync("key")).Value.Reveal().ShouldBe("  text  ");
    }

    /// <summary>Proves ciphertext and classification are authenticated and never copied to effective configuration on failure.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~PayloadSwap</code></example>
    [Fact]
    public async Task PayloadSwap_OrSensitivityTampering_RejectsReadsAndWithdrawsFailedSnapshot()
    {
        // Arrange
        var keys = new Dictionary<string, byte[]> { ["active"] = new byte[32] };
        await using var sut = await this.StartAsync(ef => ef.WithEncryption(true, "active", keys)
            .WithSeeds(seeds => seeds.Add("alpha", "sentinel-one").Add("beta", "sentinel-two"))
            .WithConfigurationProvider());
        sut.Configuration["alpha"].ShouldBe("sentinel-one");
        await using var db = this.OpenDatabase();
        var rows = await db.SecretVersions.OrderBy(x => x.SecretId).ToArrayAsync();
        rows.All(x => x.Encrypted && !Encoding.UTF8.GetString(x.Payload).Contains("sentinel")).ShouldBeTrue();

        // Act
        (rows[0].Payload, rows[1].Payload) = (rows[1].Payload, rows[0].Payload);
        await db.SaveChangesAsync();
        ((IConfigurationRoot)sut.Configuration).Reload();

        // Assert
        sut.Configuration["alpha"].ShouldBeNull();
        sut.Configuration["beta"].ShouldBeNull();
        (await sut.Provider.GetAsync("alpha")).IsFailure.ShouldBeTrue();
        (rows[0].Payload, rows[1].Payload) = (rows[1].Payload, rows[0].Payload);
        rows[0].IsSecret = false;
        (await db.SecretNames.SingleAsync(x => x.SecretId == rows[0].SecretId)).IsSecret = false;
        await db.SaveChangesAsync();
        (await sut.Provider.GetAsync("alpha")).IsFailure.ShouldBeTrue();
        (await sut.Provider.GetAsync("beta")).Value.Reveal().ShouldBe("sentinel-two");
        rows[0].IsSecret = true;
        await db.SecretNames.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.IsSecret, true));
        await db.SaveChangesAsync();
        ((IConfigurationRoot)sut.Configuration).Reload();
        sut.Configuration["alpha"].ShouldBe("sentinel-one");
    }
}
