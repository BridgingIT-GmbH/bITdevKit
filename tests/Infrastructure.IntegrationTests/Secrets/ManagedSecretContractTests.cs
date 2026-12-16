// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets;

using System.Security.Cryptography;
using System.Text;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ContractContext = SecretDatabaseFixture.ContractContext;

/// <summary>Exercises the same public Secrets lifecycle against each durable managed provider.</summary>
/// <example><code>await sut.SetAsync_CompetingEdits_CommitsOneRevision("sqlite");</code></example>
[Trait("IntegrationPhase", "06")]
public sealed class ManagedSecretContractTests(SecretDatabaseFixture databases) : IClassFixture<SecretDatabaseFixture>
{
    private const string Name = "Shipping-Key";

    /// <summary>Requires one winner when two writers submit the same observed revision under different casing.</summary>
    /// <example><code>await sut.SetAsync_CompetingEdits_CommitsOneRevision("postgres");</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("litedb")]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    public async Task SetAsync_CompetingEdits_CommitsOneRevision(string engine)
    {
        // Arrange
        var database = await this.CreateAsync(engine);
        await using var sut = await OpenAsync(database, NewKey());
        var first = Success(await sut.Service.SetAsync(Name, "initial"));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Result<SecretInfo>> EditAsync(string key, string value)
        {
            await start.Task;
            return await sut.Service.SetAsync(key, value, expectedRevision: first.Revision);
        }

        // Act
        var edits = new[] { EditAsync(Name, "left"), EditAsync("SHIPPING-KEY", "right") };
        start.SetResult();
        var results = await Task.WhenAll(edits);

        // Assert
        var winner = results.Single(result => result.IsSuccess).Value;
        Failure(results.Single(result => result.IsFailure), "SecretConflict");
        winner.Version.ShouldBe("2");
        winner.Revision.ShouldNotBe(first.Revision);
        Success(await sut.Reader.GetAsync("shipping-key")).Reveal().ShouldBe(results[0].IsSuccess ? "left" : "right");
        Failure(await sut.Service.DeleteAsync(Name, first.Revision), "SecretConflict");
        var history = Success(await sut.Service.ListVersionsAsync(Name)).Items;
        history.Select(item => item.Version).ShouldBe(["2", "1"]);
        history.Single(item => item.IsCurrent).Revision.ShouldBe(winner.Revision);
        Success(await sut.Service.ListAsync()).Items.Single().Name.ShouldBe(Name);
    }

    /// <summary>Restores version three after re-encrypting retained history and retiring the original key.</summary>
    /// <example><code>await sut.RestoreVersionAsync_AfterSixWrites_CopiesClassificationIntoVersionSeven("litedb");</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("litedb")]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    public async Task RestoreVersionAsync_AfterSixWrites_CopiesClassificationIntoVersionSeven(string engine)
    {
        // Arrange
        var database = await this.CreateAsync(engine);
        var original = NewKey();
        var replacement = NewKey();
        var expires = database.Clock.GetUtcNow().AddDays(1);
        await using (var writer = await OpenAsync(database, original))
        {
            for (var version = 1; version <= 6; version++)
            {
                Success(await writer.Service.SetAsync(Name, $"value-{version}", isSecret: version != 3, expiresAt: expires));
            }

            var retained = Success(await writer.Service.ListVersionsAsync(Name)).Items;
            retained.Select(item => item.Version).ShouldBe(["6", "5", "4", "3", "2"]);
            retained.Single(item => item.IsCurrent).Version.ShouldBe("6");
            Failure(await writer.Service.RestoreVersionAsync(Name, "1"), "SecretMissing");
            Success(await writer.Service.GetInfoAsync(Name)).Version.ShouldBe("6");
        }

        await using (var migration = await OpenAsync(database, replacement, activeId: "B", previous: original))
        {
            var report = Success(await migration.Service.ReEncryptAllAsync());
            (report.Migrated, report.Skipped, report.Failed).ShouldBe((5, 0, 0));
        }

        // Act
        await using var sut = await OpenAsync(database, replacement, activeId: "B");
        var before = Success(await sut.Service.GetInfoAsync(Name));
        var restored = Success(await sut.Service.RestoreVersionAsync(Name, "3", before.Revision));

        // Assert
        restored.Version.ShouldBe("7");
        restored.IsSecret.ShouldBeFalse();
        restored.ExpiresAt.ShouldBe(expires);
        Success(await sut.Reader.GetDisplayValueAsync(Name, "7")).ShouldBe("value-3");
        var history = Success(await sut.Service.ListVersionsAsync(Name)).Items;
        history.Select(item => item.Version).ShouldBe(["7", "6", "5", "4", "3"]);
        history.Single(item => item.IsCurrent).Version.ShouldBe("7");
        Failure(await sut.Service.RestoreVersionAsync(Name, "4", before.Revision), "SecretConflict");
        var disabled = Success(await sut.Service.DisableAsync(Name, restored.Revision));
        Failure(await sut.Reader.GetAsync(Name), "SecretDisabled");
        database.Clock.AdjustTime(expires);
        Success(await sut.Service.EnableAsync(Name, disabled.Revision)).Version.ShouldBe("7");
        Failure(await sut.Reader.GetAsync(Name), "SecretExpired");
    }

    /// <summary>Checks that a deleted name stays reserved and recovery preserves the disabled history until the deadline.</summary>
    /// <example><code>await sut.RecoverAsync_AtDeadline_ReservesNameUntilTwoWorkersFinish("sqlserver");</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("litedb")]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    public async Task RecoverAsync_AtDeadline_ReservesNameUntilTwoWorkersFinish(string engine)
    {
        // Arrange
        var database = await this.CreateAsync(engine);
        var key = NewKey();
        var expires = database.Clock.GetUtcNow().AddDays(30);
        await using (var sut = await OpenAsync(database, key))
        {
            await WaitForSweepAsync(sut.Host.Services.GetRequiredService<SecretsRetentionWorker>());
            for (var version = 1; version <= 5; version++)
            {
                Success(await sut.Service.SetAsync(Name, $"value-{version}", isSecret: false, expiresAt: expires));
            }

            Success(await sut.Reader.GetAsync(Name)).Reveal().ShouldBe("value-5");
            var disabled = Success(await sut.Service.DisableAsync(Name));
            var deleted = Success(await sut.Service.DeleteAsync(Name, disabled.Revision));
            deleted.DeletedAt.ShouldBe(database.Clock.GetUtcNow());
            deleted.RecoverUntil.ShouldBe(deleted.DeletedAt.Value.AddDays(7));
            Failure(await sut.Reader.GetAsync(Name), "SecretDeleted");
            Failure(await sut.Service.SetAsync(Name, "reserved"), "SecretDeleted");
            Success(await sut.Service.ListAsync()).Items.ShouldBeEmpty();
            Success(await sut.Service.ListDeletedAsync()).Items.Single().RecoverUntil.ShouldBe(deleted.RecoverUntil);

            // Act just before the deadline, then exactly at the next deadline without running timers.
            database.Clock.AdjustTime(deleted.RecoverUntil.Value.AddMilliseconds(-1));
            var recovered = Success(await sut.Service.RecoverAsync(Name, deleted.Revision));
            recovered.Version.ShouldBe("5");
            recovered.Enabled.ShouldBeFalse();
            recovered.IsSecret.ShouldBeFalse();
            recovered.ExpiresAt.ShouldBe(expires);
            Failure(await sut.Reader.GetAsync(Name), "SecretDisabled");
            Success(await sut.Service.ListVersionsAsync(Name)).Items.Count.ShouldBe(5);
            var pending = Success(await sut.Service.DeleteAsync(Name, recovered.Revision));
            database.Clock.AdjustTime(pending.RecoverUntil.Value);
            Failure(await sut.Service.RecoverAsync(Name, pending.Revision), "SecretRecoveryExpired");
            Failure(await sut.Service.SetAsync(Name, "still-reserved"), "SecretDeleted");
            Success(await sut.Service.ListDeletedAsync()).Items.Single().Version.ShouldBe("5");
        }

        await RunWorkersAsync(database, key);

        // Assert
        await using var restarted = await OpenAsync(database, key);
        Success(await restarted.Service.ListDeletedAsync()).Items.ShouldBeEmpty();
        Success(await restarted.Service.GetEncryptionSummaryAsync()).ByKey.ShouldBeEmpty();
        Success(await restarted.Service.SetAsync(Name, "reused")).Version.ShouldBe("1");
        Success(await restarted.Reader.GetAsync(Name)).Reveal().ShouldBe("reused");
        Success(await restarted.Service.ListVersionsAsync(Name)).Items.Count.ShouldBe(1);
    }

    /// <summary>Verifies that development placeholders are accepted when encryption is optional and malformed keys always fail.</summary>
    /// <example><code>await sut.SetAsync_InvalidEncryption_NeverFallsBackToPlaintext("sqlite");</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("litedb")]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    public async Task SetAsync_InvalidEncryption_NeverFallsBackToPlaintext(string engine)
    {
        // Arrange
        var database = await this.CreateAsync(engine);
        await using (var development = await OpenAsync(database, "  "))
        {
            Success(await development.Service.SetAsync(Name, "development"));
            var summary = Success(await development.Service.GetEncryptionSummaryAsync());
            summary.Enabled.ShouldBeFalse();
            summary.Plaintext.ShouldBe(1);
        }

        // Act
        foreach (var requireEncryption in new[] { false, true })
        {
            foreach (var key in new[] { "bad-base64!", Convert.ToBase64String(new byte[31]), " " })
            {
                if (!requireEncryption && string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                await using var sut = await OpenAsync(database, key, requireEncryption: requireEncryption);
                Failure(await sut.Reader.GetAsync(Name), "ConfigurationError");
                Failure(await sut.Service.SetAsync(Name, "blocked"), "ConfigurationError");
            }

            await using var missing = await OpenAsync(database, null, activeId: "B", previous: NewKey(), requireEncryption: requireEncryption);
            Failure(await missing.Service.SetAsync(Name, "missing-key"), "ConfigurationError");
        }

        // Assert
        await using var restarted = await OpenAsync(database);
        Success(await restarted.Reader.GetAsync(Name)).Reveal().ShouldBe("development");
        Success(await restarted.Service.ListVersionsAsync(Name)).Items.Single().Version.ShouldBe("1");
    }

    /// <summary>Retries a partial migration, including recoverable binary values, without revising successful records.</summary>
    /// <example><code>await sut.ReEncryptAllAsync_HistoricalKeyRestored_MigratesOnlyRemainingVersions("postgres");</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("litedb")]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    public async Task ReEncryptAllAsync_HistoricalKeyRestored_MigratesOnlyRemainingVersions(string engine)
    {
        // Arrange
        var database = await this.CreateAsync(engine);
        var original = NewKey();
        var replacement = NewKey();
        var bytes = new byte[] { 0, 255, 254, 0, 97, 128 };
        var expires = database.Clock.GetUtcNow().AddDays(30);
        await using (var plaintext = await OpenAsync(database))
        {
            Success(await plaintext.Service.SetAsync("plain", "YWJjZA==", isSecret: false));
        }

        await using (var previous = await OpenAsync(database, original))
        {
            Success(await previous.Service.SetAsync(Name, bytes, expiresAt: expires));
            Success(await previous.Service.SetAsync("recoverable", "retained"));
            Success(await previous.Service.DeleteAsync("recoverable"));
        }

        // Act. The fluent key set replaces the entire configured set, including the old key A.
        var onlyReplacement = new Dictionary<string, byte[]> { ["B"] = Convert.FromBase64String(replacement) };
        await using (var missing = await OpenAsync(database, original, requireEncryption: true, overrideKeys: ("B", onlyReplacement)))
        {
            Failure(await missing.Reader.GetAsync("plain"), "SecretEncryption");
            Failure(await missing.Reader.GetBinaryAsync(Name), "SecretEncryption");
            Success(await missing.Service.SetAsync("current", "new"));
            var summary = Success(await missing.Service.GetEncryptionSummaryAsync());
            (summary.Plaintext, summary.ByKey["A"], summary.ByKey["B"]).ShouldBe((1L, 2L, 1L));
            var partial = Success(await missing.Service.ReEncryptAllAsync());
            (partial.Migrated, partial.Skipped, partial.Failed).ShouldBe((1, 1, 2));
            partial.FailedNames.Order().ShouldBe(new[] { Name, "recoverable" }.Order());
            partial.FailureReasons.Values.ShouldAllBe(reason => reason == "SecretEncryption");
            Failure(await missing.Reader.GetBinaryAsync(Name), "SecretEncryption");
        }

        await using (var sut = await OpenAsync(database, replacement, activeId: "B", previous: original, requireEncryption: true))
        {
            Success(await sut.Reader.GetBinaryAsync(Name)).Reveal().ShouldBe(bytes);
            var before = Success(await sut.Service.GetInfoAsync(Name));
            var retried = Success(await sut.Service.ReEncryptAllAsync());
            (retried.Migrated, retried.Skipped, retried.Failed).ShouldBe((2, 2, 0));
            var repeated = Success(await sut.Service.ReEncryptAllAsync());
            (repeated.Migrated, repeated.Skipped, repeated.Failed).ShouldBe((0, 4, 0));
            Success(await sut.Service.GetInfoAsync(Name)).ShouldBe(before);
        }

        // Assert after retiring the old key and clearing every process-local cache.
        await using var restarted = await OpenAsync(database, replacement, activeId: "B", requireEncryption: true);
        var final = Success(await restarted.Service.GetEncryptionSummaryAsync());
        final.Plaintext.ShouldBe(0);
        final.ByKey.Single().ShouldBe(new KeyValuePair<string, long>("B", 4));
        Success(await restarted.Reader.GetDisplayValueAsync("plain", "1")).ShouldBe("YWJjZA==");
        var binary = Success(await restarted.Reader.GetBinaryAsync(Name));
        binary.Reveal().ShouldBe(bytes);
        binary.Info.ExpiresAt.ShouldBe(expires);
        binary.Info.Version.ShouldBe("1");
        binary.Info.ContentType.ShouldBe("application/octet-stream");
        Failure(await restarted.Reader.GetAsync(Name), "SecretTypeMismatch");
        Success(await restarted.Service.RecoverAsync("recoverable")).Version.ShouldBe("1");
        Success(await restarted.Reader.GetAsync("recoverable")).Reveal().ShouldBe("retained");
        Success(await restarted.Reader.GetAsync("current")).Reveal().ShouldBe("new");
    }

    /// <summary>Requires authenticated payloads to match both their owner and the stored version metadata.</summary>
    /// <example><code>await sut.GetAsync_TamperedRecords_RejectsSwapsAndClassificationChanges("sqlite");</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("litedb")]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    public async Task GetAsync_TamperedRecords_RejectsSwapsAndClassificationChanges(string engine)
    {
        // Arrange
        var database = await this.CreateAsync(engine);
        var key = NewKey();
        var sentinel = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
        await using (var writer = await OpenAsync(database, key))
        {
            foreach (var name in new[] { "owner", "swapped", "history", "corrupt", "classified" })
            {
                Success(await writer.Service.SetAsync(name, sentinel));
            }

            Success(await writer.Service.SetAsync("history", "new-value"));
            var repository = writer.Host.Services.GetRequiredService<ManagedSecretStore>().Repository;
            async Task<StoredSecret> ReadAsync(string name, string version = null) =>
                Success(await repository.ReadAsync(SecretNames.Normalize(name), version, default));

            async Task ReplaceAsync(string name, byte[] payload)
            {
                var current = await ReadAsync(name);
                var forged = new StoredSecret(current.Info, payload, true, current.KeyId);
                (await repository.ReplacePayloadAsync(current, forged, default)).IsSuccess.ShouldBeTrue();
            }

            var owner = await ReadAsync("owner");
            owner.Encrypted.ShouldBeTrue();
            owner.GetPayload().AsSpan().IndexOf(Encoding.UTF8.GetBytes(sentinel)).ShouldBe(-1);

            // Act on persisted records, bypassing normal writes and their encryption.
            await ReplaceAsync("swapped", owner.GetPayload());
            await ReplaceAsync("history", (await ReadAsync("history", "1")).GetPayload());
            var corrupt = (await ReadAsync("corrupt")).GetPayload();
            corrupt[^1] ^= 1;
            await ReplaceAsync("corrupt", corrupt);
            await ChangeClassificationAsync(writer.Host.Services, engine);
        }

        // Assert with a fresh host so no local cache can hide a storage fault.
        await using var sut = await OpenAsync(database, key);
        foreach (var name in new[] { "swapped", "history", "corrupt", "classified" })
        {
            var result = await sut.Reader.GetAsync(name);
            Failure(result, "SecretEncryption");
            result.ToString().ShouldNotContain(sentinel);
        }

        Failure(await sut.Reader.GetDisplayValueAsync("classified", "1"), "SecretEncryption");
        Success(await sut.Reader.GetAsync("owner")).Reveal().ShouldBe(sentinel);
    }

    /// <summary>Starts two independent EF seeders and verifies that restart preserves edited and reserved names.</summary>
    /// <example><code>await sut.StartAsync_ConcurrentSeeders_OnlyInsertMissingKeys("postgres");</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("sqlserver")]
    [InlineData("postgres")]
    public async Task StartAsync_ConcurrentSeeders_OnlyInsertMissingKeys(string engine)
    {
        // Arrange
        var database = await this.CreateAsync(engine);
        var key = NewKey();
        var ready = new DatabaseReadyService();
        var first = await OpenAsync(database, key, writes: false, seeds: true, ready: ready);
        await using (first)
        await using (var second = await OpenAsync(database, key, writes: false, seeds: true, ready: ready))
        {
            // Act
            ready.SetReady(nameof(ContractContext));
            await Task.WhenAll(first.Available, second.Available).WaitAsync(TimeSpan.FromSeconds(15));

            // Assert
            foreach (var sut in new[] { first, second })
            {
                Success(await sut.Reader.GetAsync(Name)).Reveal().ShouldBe("seed");
                Failure(await sut.Service.SetAsync(Name, "denied"), "SecretDenied");
                foreach (var name in new[] { Name, "reserved" })
                {
                    Success(await sut.Service.ListVersionsAsync(name)).Items.Single().Version.ShouldBe("1");
                }
            }
        }

        await using (var writer = await OpenAsync(database, key))
        {
            Success(await writer.Service.SetAsync(Name, "edited")).Version.ShouldBe("2");
            Success(await writer.Service.DeleteAsync("reserved"));
        }

        await using var restarted = await OpenAsync(database, key, writes: false, seeds: true);
        await restarted.Available.WaitAsync(TimeSpan.FromSeconds(15));
        Success(await restarted.Reader.GetAsync(Name)).Reveal().ShouldBe("edited");
        Success(await restarted.Service.ListVersionsAsync(Name)).Items.Count.ShouldBe(2);
        Failure(await restarted.Reader.GetAsync("reserved"), "SecretDeleted");
        Success(await restarted.Service.ListDeletedAsync()).Items.Single().Version.ShouldBe("1");
    }

    private static async Task ChangeClassificationAsync(IServiceProvider services, string engine)
    {
        // Change both copies so a simple metadata consistency check cannot detect the edit.
        if (engine == "litedb")
        {
            var feature = new LiteDbFeatureDatabase(services.GetRequiredService<IServiceScopeFactory>(),
                new LiteDbFeatureOptions { CollectionPrefix = "secrets" });
            (await feature.ExecuteNativeAsync(db =>
            {
                var names = db.GetCollection<global::LiteDB.BsonDocument>("secrets_names");
                var versions = db.GetCollection<global::LiteDB.BsonDocument>("secrets_versions");
                var name = names.FindAll().Single(row => row["Name"].AsString == "classified");
                var version = versions.FindAll().Single(row => row["SecretId"] == name["_id"]);
                name["IsSecret"] = false;
                version["IsSecret"] = false;
                return names.Update(name) && versions.Update(version);
            })).ShouldBeTrue();
            return;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ContractContext>();
        var metadata = await db.SecretNames.SingleAsync(row => row.Name == "classified");
        var payload = await db.SecretVersions.SingleAsync(row => row.SecretId == metadata.SecretId);
        metadata.IsSecret = false;
        payload.IsSecret = false;
        (await db.SaveChangesAsync()).ShouldBe(2);
    }

    private static async Task RunWorkersAsync(Database database, string key)
    {
        var logger = Substitute.For<ILogger<SecretsRetentionWorker>>();
        using var host = BuildHost(database, key, writes: false, retentionLog: logger);
        var first = host.Services.GetRequiredService<SecretsRetentionWorker>();
        // LiteDB permits a single owner. Both workers get fresh scopes and the same ApplicationStarted signal.
        using var second = ActivatorUtilities.CreateInstance<SecretsRetentionWorker>(host.Services);
        await second.StartAsync(default);
        try
        {
            await host.StartAsync();
            await Task.WhenAll(WaitForSweepAsync(first), WaitForSweepAsync(second));

            var reports = logger.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
                .Select(call => call.GetArguments()[2])
                .OfType<IEnumerable<KeyValuePair<string, object>>>()
                .Select(fields => fields.ToDictionary())
                .Where(fields => fields.ContainsKey("RemovedNames"))
                .ToArray();
            reports.Length.ShouldBe(2);
            reports.Sum(report => (int)report["RemovedNames"]).ShouldBe(1);
            reports.Sum(report => (int)report["RemovedVersions"]).ShouldBe(5);
            reports.Sum(report => (int)report["Failed"]).ShouldBe(0);
        }
        finally
        {
            await second.StopAsync(default);
            await host.StopAsync();
        }
    }

    private static async Task WaitForSweepAsync(SecretsRetentionWorker worker)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (worker.GetStatus().LastWorkFinishedAt == null)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private async Task<Database> CreateAsync(string engine) =>
        new(engine, await databases.CreateAsync(engine), new FakeTimeProvider());

    private static IHost BuildHost(Database database, string key, string activeId = "A",
        string previous = null, bool requireEncryption = false, bool writes = true, bool seeds = false,
        IDatabaseReadyService ready = null, ILogger<SecretsRetentionWorker> retentionLog = null,
        (string Active, IReadOnlyDictionary<string, byte[]> Values)? overrideKeys = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var services = builder.Services;
        database.Register(services);
        services.AddSingleton<TimeProvider>(database.Clock);
        if (ready != null)
        {
            services.AddSingleton(ready);
        }

        if (retentionLog != null)
        {
            services.AddSingleton(retentionLog);
        }

        var configuration = builder.Configuration;
        if (key != null || previous != null)
        {
            configuration["Secrets:Encryption:ActiveKeyId"] = activeId;
            if (key != null)
            {
                configuration[$"Secrets:Encryption:Keys:{activeId}"] = key;
            }

            if (previous != null)
            {
                configuration["Secrets:Encryption:Keys:A"] = previous;
            }
        }

        void Configure<T>(ManagedSecretsBuilder<T> store) where T : ManagedSecretsBuilder<T>
        {
            if (overrideKeys is { } keys)
            {
                store.WithEncryption(true, keys.Active, keys.Values);
            }
            else if (requireEncryption)
            {
                store.WithEncryption(true);
            }
            else
            {
                store.WithEncryption();
            }
        }

        services.AddSecrets(configuration, secrets =>
        {
            secrets.AllowSecretOperations(writes);
            if (database.Engine == "litedb")
            {
                secrets.WithLiteDb(store => Configure(store));
            }
            else
            {
                secrets.WithEntityFramework<ContractContext>(store =>
                {
                    Configure(store);
                    if (seeds)
                    {
                        store.WithSeeds(values => values.Add(Name, "seed").Add("reserved", "existing"));
                    }
                });
            }
        });

        return builder.Build();
    }

    private static async Task<SecretHost> OpenAsync(Database database, string key = null, string activeId = "A",
        string previous = null, bool requireEncryption = false, bool writes = true, bool seeds = false,
        IDatabaseReadyService ready = null, (string Active, IReadOnlyDictionary<string, byte[]> Values)? overrideKeys = null)
    {
        var host = BuildHost(database, key, activeId, previous, requireEncryption, writes, seeds, ready, overrideKeys: overrideKeys);
        try
        {
            var available = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Services.GetRequiredService<SecretChanges>().Ready += () => available.TrySetResult();
            await host.StartAsync();
            return new SecretHost(host, host.Services.GetRequiredService<ISecretService>(),
                host.Services.GetRequiredService<ISecretProvider>(), available.Task);
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static T Success<T>(Result<T> result)
    {
        result.IsSuccess.ShouldBeTrue(SecretFailure.Code(result));
        return result.Value;
    }

    private static void Failure(IResult result, string code)
    {
        result.IsFailure.ShouldBeTrue();
        result.Errors.Single().ShouldBeOfType<IntegrationError>().Code.ShouldBe(code);
    }

    private sealed record Database(string Engine, Action<IServiceCollection> Register, FakeTimeProvider Clock);

    private sealed record SecretHost(IHost Host, ISecretService Service, ISecretProvider Reader, Task Available) : IAsyncDisposable
    {
        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            using (this.Host)
            {
                await this.Host.StopAsync();
            }
        }
    }
}
