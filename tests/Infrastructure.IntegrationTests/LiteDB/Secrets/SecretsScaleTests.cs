// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.Secrets;

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using BridgingIT.DevKit.Tests.Secrets;
using global::LiteDB;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Qualifies the native owner, indexed collections and conditional writes using disposable data.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~LiteDB.Secrets.SecretsScaleTests</code></example>
[Collection("SecretsScale")]
[Trait("IntegrationPhase", "11")]
public sealed class SecretsScaleTests
{
    /// <summary>Seeds mixed versions in bounded native transactions and records eight workloads.</summary>
    /// <example><code>await tests.RunAsync_MixedVersions_UsesIndexedNativeAccess(10000);</code></example>
    [Theory]
    [InlineData(10_000)]
    [InlineData(100_000)]
    [Trait("Category", "SecretsScale")]
    public async Task RunAsync_MixedVersions_UsesIndexedNativeAccess(int count)
    {
        LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
        var directory = Directory.CreateTempSubdirectory("bdk-native-secrets-scale-");
        try
        {
            var services = new ServiceCollection();
            services.AddLiteDbDatabase(options => options.ConnectionString = Path.Combine(directory.FullName, "scale.db"));
            var keys = new Dictionary<string, byte[]> { ["active"] = RandomNumberGenerator.GetBytes(32) };
            services.AddSecrets(s => s.WithLiteDb(db => db.WithEncryption(true, "active", keys)).AllowSecretOperations());
            await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            var sut = host.GetRequiredService<ManagedSecretStore>();
            var repository = (LiteDbSecretsProvider)sut.Repository;
            var feature = new LiteDbFeatureDatabase(host.GetRequiredService<IServiceScopeFactory>(), new() { CollectionPrefix = "secrets" });
            await repository.InitializeAsync();
            await SeedAsync(feature, count);

            await SecretsScaleFixture.RunAsync("litedb", count, sut,
                async (from, until, size) => (await repository.ListExpiringAsync(from, until, size)).Value.Items.Select(item => item.Name).ToArray(),
                InspectAsync, () => feature.InspectAsync(db => Verify(db, count)));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static async Task SeedAsync(LiteDbFeatureDatabase feature, int count)
    {
        foreach (var ids in Enumerable.Range(1, count).Chunk(500))
        {
            await feature.ExecuteNativeAsync(db =>
            {
                var names = db.GetCollection<BsonDocument>("secrets_names", BsonAutoId.Int64);
                var versions = db.GetCollection<BsonDocument>("secrets_versions");
                var metadata = ids.Select(id => new SecretInfo(SecretsScaleFixture.Name(id, count), "5", Guid.NewGuid().ToString("N"),
                    ExpiresAt: SecretsScaleFixture.Epoch.AddMinutes(id))).ToArray();
                names.InsertBulk(metadata.Select((info, index) => LiteDbSecretDocuments.Name(info, ids[index])), ids.Length).ShouldBe(ids.Length);
                var rows = metadata.SelectMany((info, index) => Enumerable.Range(1, 5).Select(number =>
                {
                    var binary = number % 2 == 0;
                    var version = info with { Version = number.ToString(CultureInfo.InvariantCulture), IsBinary = binary };
                    return LiteDbSecretDocuments.Version(ids[index], new(version, binary ? new byte[] { 0, 0xff } : "value"u8.ToArray(), false, null));
                }));
                versions.InsertBulk(rows, 500).ShouldBe(ids.Length * 5);
                return true;
            });
        }
    }

    private static async Task<SecretScaleEvidence> InspectAsync(string operation, Func<Task> run)
    {
        var calls = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "BridgingIT.DevKit.LiteDb.Secrets",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = calls.Add
        };
        ActivitySource.AddActivityListener(listener);
        await run();
        var plans = new List<string>();
        foreach (var call in calls.Where(call => call.OperationName == "query"))
        {
            var index = call.GetTagItem("index") as string;
            var access = call.GetTagItem("access") as string;
            var fields = call.GetTagItem("fields") as string;
            index.ShouldNotBeNullOrEmpty();
            access.ShouldBeOneOf("INDEX SEEK", "INDEX RANGE SCAN");
            if (operation is "first-page" or "deep-page")
            {
                index.ShouldBe("PageKey");
                access.ShouldBe("INDEX RANGE SCAN");
            }

            if (operation == "expiry")
            {
                index.ShouldBe("ExpiryKey");
            }

            if (operation == "history" && index == "_id")
            {
                fields.ShouldNotBe("\"$\"");
                fields.ShouldNotContain("Payload");
            }

            plans.Add($"{index} {access}, fields {fields}, rows {call.GetTagItem("rows")}");
        }

        return new(calls.Count, calls.Sum(call => (int)call.GetTagItem("rows")),
            "Native index matches plus affected documents. GetPlan excludes residual scans.", plans.Distinct().ToArray());
    }

    private static IReadOnlyDictionary<string, long> Verify(LiteDatabase db, int count)
    {
        var names = db.GetCollection<BsonDocument>("secrets_names").Query().OrderBy("$._id").Select("{ id: $._id }");
        var versions = db.GetCollection<BsonDocument>("secrets_versions").Query().OrderBy("$._id").Select("{ id: $.SecretId }");
        names.ToEnumerable().Select(row => row["id"].AsInt64).SequenceEqual(Enumerable.Range(1, count).Select(i => (long)i)).ShouldBeTrue();
        versions.ToEnumerable().Select(row => row["id"].AsInt64)
            .SequenceEqual(Enumerable.Range(0, count * 5).Select(i => 1L + i / 5)).ShouldBeTrue();

        var sizes = new Dictionary<string, long>();
        using var pages = db.Execute("SELECT $ FROM $dump WHERE pageType = 'Index'");
        while (pages.Read())
        {
            var page = pages.Current.AsDocument;
            var collection = page["collection"].AsString;
            sizes[collection] = sizes.GetValueOrDefault(collection) + page["usedBytes"].AsInt32;
        }

        return sizes;
    }
}

/// <summary>Isolates file-based scale measurements from other test collections.</summary>
/// <example><code>[Collection("SecretsScale")]</code></example>
[CollectionDefinition("SecretsScale", DisableParallelization = true)]
public sealed class SecretsScaleCollection;
