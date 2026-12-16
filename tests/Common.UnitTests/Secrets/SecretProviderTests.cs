namespace BridgingIT.DevKit.Common.UnitTests.Secrets;

using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Common.UnitTests.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

/// <summary>Exercises the worker-only secret APIs, local providers, and disclosure boundaries.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SecretProviderTests</code></example>
[Trait("IntegrationPhase", "02")]
public sealed class SecretProviderTests
{
    private const string Sentinel = "sentinel-do-not-disclose-1192";

    /// <summary>Reusing a registration across test hosts keeps each store and the original seed independent.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithInMemory_SharedRegistration</code></example>
    [Fact]
    public async Task WithInMemory_SharedRegistration_IsolatesChangesPerHost()
    {
        var seed = new Dictionary<string, string> { ["shipping-key"] = "initial" };
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithInMemory(seed).AllowSecretOperations());
        await using var first = services.BuildServiceProvider(validateScopes: true);
        await using var second = services.BuildServiceProvider(validateScopes: true);
        var sut = first.GetRequiredService<ISecretService>();
        var reader = first.GetRequiredService<ISecretProvider>();
        var other = second.GetRequiredService<ISecretProvider>();

        (await sut.SetAsync("shipping-key", "rotated")).IsSuccess.ShouldBeTrue();
        (await reader.GetAsync("shipping-key")).Value.Reveal().ShouldBe("rotated");
        (await other.GetAsync("shipping-key")).Value.Reveal().ShouldBe("initial");

        (await sut.DeleteAsync("shipping-key")).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await reader.GetAsync("shipping-key")).ShouldBe("SecretMissing");
        (await other.GetAsync("shipping-key")).Value.Reveal().ShouldBe("initial");
        seed["shipping-key"].ShouldBe("initial");
    }

    /// <summary>Configuration can seed the test store without granting permission to change it.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithInMemory_ConfiguredValues</code></example>
    [Fact]
    public async Task WithInMemory_ConfiguredValues_ReadsSnapshotAndDeniesWritesByDefault()
    {
        using var settings = new ConfigurationManager
        {
            ["Secrets:Provider"] = "InMemory",
            ["Secrets:Values:shipping-key"] = "initial"
        };
        await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(settings));
        var sut = host.Services.GetRequiredService<ISecretProvider>();
        var service = host.Services.GetRequiredService<ISecretService>();

        settings["Secrets:Values:shipping-key"] = "changed";
        var write = await service.SetAsync("shipping-key", "rotated");

        SecretFailure.Code(write).ShouldBe("SecretDenied");
        (await sut.GetAsync("shipping-key")).Value.Reveal().ShouldBe("initial");
        settings["Secrets:Values:shipping-key"].ShouldBe("changed");
    }

    /// <summary>Preserves empty text and whitespace while keeping ordinary output redacted.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Text_RoundTrips</code></example>
    [Theory]
    [InlineData("")]
    [InlineData("  \n ")]
    [InlineData(Sentinel)]
    [InlineData("YWJjZA==")]
    public async Task Text_RoundTripsWithoutImplicitDisclosure(string value)
    {
        await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s =>
            s.WithInMemory(new Dictionary<string, string> { ["Partner"] = value })));
        var sut = host.Services.GetRequiredService<ISecretProvider>();

        var result = await sut.GetAsync("PARTNER");

        result.IsSuccess.ShouldBeTrue();
        result.Value.Reveal().ShouldBe(value);
        result.Value.GetDisplayValue().ShouldBe("[redacted]");
        result.Value.ToString().ShouldBe("[redacted]");
        JsonSerializer.Serialize(result).ShouldNotContain(Sentinel);
        JsonSerializer.Serialize(result).ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(Sentinel)));
        SecretFailure.Code(await sut.GetBinaryAsync("Partner")).ShouldBe("SecretTypeMismatch");
        SecretFailure.Code(await sut.GetAsync("missing")).ShouldBe("SecretMissing");
    }

    /// <summary>Ensures byte ownership, expiring values, and metadata-only writes from worker code.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Binary_Copies</code></example>
    [Fact]
    public async Task Binary_CopiesInputAndOutputAndHonorsExpiry()
    {
        await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s =>
            s.WithInMemory().AllowSecretOperations().WithCache(c => c.Enabled())));
        var sut = host.Services.GetRequiredService<ISecretProvider>();
        var service = host.Services.GetRequiredService<ISecretService>();
        byte[] source = [0, 255, 54, 91];
        var outcome = await service.SetAsync("bundle", source, expiresAt: host.Clock.GetUtcNow().AddSeconds(10));
        source[1] = 0;

        var first = await sut.GetBinaryAsync("bundle");
        first.Value.Reveal()[1] = 0;

        outcome.Value.ContentType.ShouldBe("application/octet-stream");
        (await sut.GetBinaryAsync("bundle")).Value.Reveal().ShouldBe(new byte[] { 0, 255, 54, 91 });
        JsonSerializer.Serialize(first).ShouldNotContain("AP82Ww==");
        SecretFailure.Code(await sut.GetAsync("bundle")).ShouldBe("SecretTypeMismatch");
        host.Clock.Advance(TimeSpan.FromSeconds(10));
        SecretFailure.Code(await sut.GetBinaryAsync("bundle")).ShouldBe("SecretExpired");
    }

    /// <summary>Requires a server-side current version and sensitivity check even when a public value is cached.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Display_Changed</code></example>
    [Fact]
    public async Task Display_ChangedClassificationOrVersion_RefusesStaleDisclosure()
    {
        var current = new SecretRecord(new("id", "1", IsSecret: false), "public"u8.ToArray());
        await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s =>
            s.WithFactory((_, _, _) => Task.FromResult(Result<SecretRecord>.Success(current))).WithCache(c => c.Enabled())));
        var sut = host.Services.GetRequiredService<ISecretProvider>();
        (await sut.GetDisplayValueAsync("id", "1")).Value.ShouldBe("public");
        current = new(new("id", "2"), Encoding.UTF8.GetBytes(Sentinel));

        var result = await sut.GetDisplayValueAsync("id", "1");

        SecretFailure.Code(result).ShouldBe("SecretDenied");
        SecretFailure.Code(await sut.GetDisplayValueAsync("id", "2")).ShouldBe("SecretDenied");
        JsonSerializer.Serialize(result).ShouldNotContain(Sentinel);
        host.Events.Any(item => item.Text.Contains(Sentinel)).ShouldBeFalse();
    }

    /// <summary>Exercises a missing provider and order-independent conflicts with no backend initialization.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Selection_Conflict</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selection_Conflict_SkipsAllAdapters(bool reverse)
    {
        var calls = 0;
        var modules = reverse ? new[] { "a", "b" } : ["b", "a"];
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            foreach (var identity in modules)
            {
                services.AddSecrets(s => s.WithStore("Custom", _ =>
                {
                    calls++;
                    return Substitute.For<ISecretStore>();
                }, identity: identity));
            }
        });
        var sut = host.Services.GetRequiredService<ISecretProvider>();

        SecretFailure.Code(await sut.GetAsync("key")).ShouldBe("ConfigurationError");
        (await sut.CheckHealthAsync()).IsFailure.ShouldBeTrue();
        host.Services.GetRequiredService<SecretStatusProvider>().GetStatus().ConfigurationError.ShouldBeTrue();
        calls.ShouldBe(0);
    }

    /// <summary>Ensures fluent false wins and provider selection coalesces across modules.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Selection_ExplicitFalse</code></example>
    [Fact]
    public async Task Selection_ExplicitFalse_DisablesConfiguredWritesAndCache()
    {
        var settings = new ConfigurationManager
        {
            ["Secrets:AllowSecretOperations"] = "true", ["Secrets:Cache:Enabled"] = "true", ["Secrets:Provider"] = "Files",
            ["Secrets:Seeds:0:Value"] = Sentinel, ["Secrets:Encryption:Keys:example"] = Sentinel
        };
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSecrets(settings, s => s.WithInMemory().AllowSecretOperations(false));
            services.AddSecrets(s => s.WithInMemory().WithCache(c => c.Enabled(false)));
        });
        var sut = host.Services.GetRequiredService<ISecretService>();

        SecretFailure.Code(await sut.SetAsync("key", Sentinel)).ShouldBe("SecretDenied");
        (await sut.ListAsync()).Value.Items.ShouldBeEmpty();
        var status = host.Services.GetRequiredService<SecretStatusProvider>().GetStatus();
        status.CacheEnabled.ShouldBeFalse();
        status.Provider.ShouldBe("InMemory");
    }

    /// <summary>Restricts configuration reads and metadata to one dedicated section.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Configuration_Restricted</code></example>
    [Fact]
    public async Task Configuration_RestrictedToSection_RemainsReadOnly()
    {
        var configuration = new ConfigurationManager { ["Values:shipping"] = Sentinel, ["outside"] = "other" };
        await using var host = IntegrationTestHost.BuildHost(services =>
            services.AddSecrets(s => s.WithConfiguration(configuration.GetSection("Values")).AllowSecretOperations()));
        var sut = host.Services.GetRequiredService<ISecretProvider>();
        var service = host.Services.GetRequiredService<ISecretService>();

        (await sut.GetAsync("Shipping")).Value.Reveal().ShouldBe(Sentinel);
        SecretFailure.Code(await sut.GetAsync("outside")).ShouldBe("SecretMissing");
        (await service.ListAsync()).Value.Items.Single().Name.ShouldBe("shipping");
        SecretFailure.Code(await service.SetAsync("shipping", "new")).ShouldBe("SecretUnsupported");
        configuration["Values:shipping"].ShouldBe(Sentinel);
    }

    /// <summary>Reads environment variables only through the specified prefix.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Environment_Dedicated</code></example>
    [Fact]
    public async Task Environment_DedicatedPrefix_RestrictsMetadata()
    {
        var prefix = "BDK_" + Guid.NewGuid().ToString("N") + "_";
        Environment.SetEnvironmentVariable(prefix + "SHIPPING", Sentinel);
        try
        {
            await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s => s.WithEnvironment(prefix)));
            var sut = host.Services.GetRequiredService<ISecretProvider>();
            (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe(Sentinel);
            SecretFailure.Code(await sut.GetAsync("PATH")).ShouldBe("SecretMissing");
            (await host.Services.GetRequiredService<ISecretService>().ListAsync()).Value.Items.Single().Name.ShouldBe("SHIPPING");
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "SHIPPING", null);
        }
    }

    /// <summary>Uses the file cache lifetime and rejects traversal and ambiguous names.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Files_Scoped</code></example>
    [Fact]
    public async Task Files_ScopedDirectory_UsesAbsoluteCacheLifetime()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Shipping");
            await File.WriteAllTextAsync(path, Sentinel);
            await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s => s.WithFiles(directory.FullName)));
            var sut = host.Services.GetRequiredService<ISecretProvider>();

            (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe(Sentinel);
            await File.WriteAllTextAsync(path, "new");
            host.Clock.Advance(TimeSpan.FromSeconds(59));
            (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe(Sentinel);
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe("new");
            SecretFailure.Code(await sut.GetAsync("../outside")).ShouldBe("SecretInvalidName");
            if (OperatingSystem.IsLinux())
            {
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, "SHIPPING"), Sentinel);
                SecretFailure.Code(await sut.GetValueAsync("shipping", true)).ShouldBe("SecretConflict");
                File.CreateSymbolicLink(Path.Combine(directory.FullName, "link"), path);
                SecretFailure.Code(await sut.GetAsync("link")).ShouldBe("SecretDenied");
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>Verifies ten readers share work and invalidation detaches stale completions.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SharedReads_Cancel</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedReads_CancelOneWaiterAndInvalidateDuringLoad(bool all)
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services =>
            services.AddSecrets(s => s.WithCache(c => c.Enabled()).WithFactory(async (_, name, _) =>
            {
                var generation = Interlocked.Increment(ref calls);
                if (generation == 1)
                {
                    await waiting.Task;
                }

                return Result<SecretRecord>.Success(SecretRecord.FromText(name, generation.ToString()));
            })));
        var sut = host.Services.GetRequiredService<ISecretProvider>();
        var service = host.Services.GetRequiredService<ISecretService>();
        using var cts = new CancellationTokenSource();
        var cancelled = sut.GetAsync("Shipping", cts.Token);
        var reads = Enumerable.Range(0, 10).Select(_ => sut.GetAsync("shipping")).ToArray();

        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);
        if (all)
        {
            (await service.InvalidateAllAsync()).Value.ShouldBe(0);
        }
        else
        {
            (await service.InvalidateAsync("shipping")).IsSuccess.ShouldBeTrue();
        }

        calls.ShouldBe(1);
        (await sut.GetAsync("Shipping")).Value.Reveal().ShouldBe("2");
        waiting.SetResult();
        foreach (var result in await Task.WhenAll(reads))
        {
            result.Value.Reveal().ShouldBe("1");
        }

        (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe("2");
        calls.ShouldBe(2);
        (await service.InvalidateAllAsync()).Value.ShouldBe(1);
    }

    /// <summary>Rejects recursive reads before waiting on a shared operation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Factory_Circular</code></example>
    [Fact]
    public async Task Factory_CircularDependency_ReturnsFailureWithoutDeadlock()
    {
        await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s =>
            s.WithFactory((scope, name, token) => scope.GetRequiredService<ISecretProvider>().GetValueAsync(name.ToUpperInvariant(), false, token))));
        var sut = host.Services.GetRequiredService<ISecretProvider>();

        var result = await sut.GetAsync("key").WaitAsync(TimeSpan.FromSeconds(2));

        SecretFailure.Code(result).ShouldBe("CircularDependency");
    }

    /// <summary>Checks health once per evaluation and keeps key failures out of provider health.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Health_ProbeOnly</code></example>
    [Fact]
    public async Task Health_ProbeOnly_NeverReadsOrListsAndRecovers()
    {
        var calls = 0;
        var reads = 0;
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSecrets(s => s.WithFactory((_, _, _) =>
            {
                reads++;
                return Task.FromResult(SecretFailure.Of<SecretRecord>("SecretMissing"));
            }, (_, _) => Task.FromResult(++calls == 1 ? SecretFailure.Of("SecretUnavailable") : Result.Success())));
            services.AddSecrets();
        });
        var sut = host.Services.GetRequiredService<HealthCheckService>();
        var status = host.Services.GetRequiredService<SecretStatusProvider>();
        var registration = host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single();
        registration.Name.ShouldBe("Secrets");
        registration.Tags.ShouldBe(["ready", "secrets"], ignoreOrder: true);
        status.GetStatus().Health.ShouldBe("Not checked");

        (await sut.CheckHealthAsync()).Status.ShouldBe(HealthStatus.Unhealthy);
        (await sut.CheckHealthAsync()).Status.ShouldBe(HealthStatus.Healthy);

        calls.ShouldBe(2);
        reads.ShouldBe(0);
        var provider = host.Services.GetRequiredService<ISecretProvider>();
        SecretFailure.Code(await provider.GetAsync("missing")).ShouldBe("SecretMissing");
        status.GetStatus().Health.ShouldBe("Healthy");
        calls.ShouldBe(2);
    }

    /// <summary>Confirms stale revisions and duplicate create attempts cannot overwrite the winning version.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Mutate_Revision</code></example>
    [Fact]
    public async Task Mutate_RevisionAndCallbacks_InvalidateBeforePublishingAndNotifyAfterFailure()
    {
        var publisher = Substitute.For<ISecretConfigurationRefresh>();
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSecrets(s => s.WithInMemory().WithCache(c => c.Enabled()).AllowSecretOperations());
            services.AddSingleton(publisher);
        });
        var sut = host.Services.GetRequiredService<ISecretService>();
        var provider = host.Services.GetRequiredService<ISecretProvider>();
        var initial = await sut.SetAsync("shipping", "public", isSecret: false, expectedRevision: "");
        (await provider.GetAsync("shipping")).Value.GetDisplayValue().ShouldBe("public");
        var observed = new List<string>();
        publisher.RefreshPathsAsync("shipping", Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            var current = await provider.GetAsync("shipping");
            observed.Add(current.Value.Reveal());
            return Result.Failure(Sentinel);
        });
        host.Services.GetRequiredService<SecretChanges>().Changed += observed.Add;

        var result = await sut.SetAsync("shipping", Sentinel, expectedRevision: initial.Value.Revision);

        result.IsSuccess.ShouldBeTrue();
        result.Value.IsSecret.ShouldBeTrue();
        observed.ShouldBe([Sentinel, "shipping"]);
        SecretFailure.Code(await sut.SetAsync("shipping", "stale", expectedRevision: initial.Value.Revision)).ShouldBe("SecretConflict");
        SecretFailure.Code(await sut.SetAsync("shipping", "duplicate", expectedRevision: "")).ShouldBe("SecretConflict");
        SecretFailure.Code(await sut.SetAsync("shipping", (string)null, isSecret: false)).ShouldBe("SecretInvalidValue");
        SecretFailure.Code(await sut.DisableAsync("shipping", initial.Value.Revision)).ShouldBe("SecretConflict");
        (await provider.GetAsync("shipping")).Value.Reveal().ShouldBe(Sentinel);
        observed.Count.ShouldBe(2);
        host.Events.Any(item => item.Text.Contains("publication failed")).ShouldBeTrue();
        host.Events.Any(item => item.Text.Contains(Sentinel)).ShouldBeFalse();
    }

    /// <summary>Enforces a combined payload budget and keeps oversize entries usable without retention.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Cache_OverBudget</code></example>
    [Fact]
    public async Task Cache_OverBudget_ReturnsIndependentBytesWithoutRetainingThem()
    {
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services =>
            services.AddSecrets(s => s.WithCache(c => c.Enabled().WithLimits(3, 5))
                .WithFactory((_, name, _) =>
                {
                    calls++;
                    return Task.FromResult(Result<SecretRecord>.Success(new(new(name, IsBinary: true), new byte[name.Length])));
                })));
        var sut = host.Services.GetRequiredService<ISecretProvider>();

        foreach (var key in new[] { "one", "two", "one", "one", "oversize", "oversize" })
        {
            (await sut.GetBinaryAsync(key)).Value.Reveal().Length.ShouldBe(key.Length);
        }

        calls.ShouldBe(5);
        var status = host.Services.GetRequiredService<SecretStatusProvider>().GetStatus();
        status.Keys.Single(item => item.Cached).Name.ShouldBe("one");
        (await host.Services.GetRequiredService<ISecretService>().InvalidateAllAsync()).Value.ShouldBe(1);
        calls.ShouldBe(5);
    }

    /// <summary>Never extends cache deadlines after a failed forced refresh and evicts confirmed unavailable keys.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Refresh_Unavailable</code></example>
    [Fact]
    public async Task Refresh_Unavailable_EvictsOnlyOnConfirmationAndKeepsOriginalDeadline()
    {
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services =>
            services.AddSecrets(s => s.WithCache(c => c.Enabled().WithLifetime(TimeSpan.FromSeconds(10)))
                .WithFactory((_, name, _) => Task.FromResult(++calls switch
                {
                    2 => throw new InvalidOperationException(Sentinel),
                    4 => SecretFailure.Of<SecretRecord>("SecretDisabled"),
                    _ => Result<SecretRecord>.Success(SecretRecord.FromText(name, calls.ToString()))
                }))));
        var sut = host.Services.GetRequiredService<ISecretProvider>();
        var management = host.Services.GetRequiredService<ISecretService>();

        (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe("1");
        host.Clock.Advance(TimeSpan.FromSeconds(9));
        var error = await management.RefreshAsync("shipping");
        SecretFailure.Code(error).ShouldBe("SecretUnavailable");
        (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe("1");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe("3");
        SecretFailure.Code(await management.RefreshAsync("shipping")).ShouldBe("SecretDisabled");
        (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe("5");
        host.Events.Any(item => item.Text.Contains(Sentinel)).ShouldBeFalse();
    }

    /// <summary>Checks custom-provider support, metadata isolation and sanitized failures.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Custom_ReadOnly</code></example>
    [Fact]
    public async Task Custom_ReadOnly_DoesNotInventHealthKeysOrForwardProviderMessages()
    {
        var store = Substitute.For<ISecretStore>();
        store.CheckReady().Returns(Result.Success());
        store.Capabilities.Returns(new SecretCapabilities(List: true, Probe: false));
        store.CheckHealthAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(SecretFailure.Of("SecretUnsupported")));
        store.ListAsync(Arg.Any<SecretQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<SecretPage>.Success(new([new("key")]))));
        store.ReadAsync("key", Arg.Any<CancellationToken>()).Returns(Task.FromResult(Result<SecretRecord>.Failure(Sentinel)));
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton(store);
            services.AddSecrets(s => s.WithProvider<ISecretStore>().AllowSecretOperations());
        });
        var service = host.Services.GetRequiredService<ISecretService>();
        var sut = host.Services.GetRequiredService<ISecretProvider>();

        (await service.ListAsync()).Value.Items.Single().Name.ShouldBe("key");
        SecretFailure.Code(await service.SetAsync("key", Sentinel)).ShouldBe("SecretUnsupported");
        (await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Status.ShouldBe(HealthStatus.Degraded);
        await store.DidNotReceiveWithAnyArgs().ReadAsync(default, default);
        await store.DidNotReceiveWithAnyArgs().SetAsync(default, default, default);
        var result = await sut.GetAsync("key");
        result.IsFailure.ShouldBeTrue();
        JsonSerializer.Serialize(result).ShouldNotContain(Sentinel);
        host.Events.Any(item => item.Text.Contains(Sentinel)).ShouldBeFalse();
    }

    /// <summary>A probe that ignores its token still respects the deadline, while caller cancellation stays cancellation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Probe_Deadline</code></example>
    [Fact]
    public async Task Probe_Deadline_BoundsUncooperativeStoreAndPreservesCancellation()
    {
        var pending = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s =>
            s.WithFactory((_, _, _) => throw new InvalidOperationException(), (_, _) => pending.Task)));
        var sut = ActivatorUtilities.CreateInstance<SecretsHealthCheck>(host.Services);
        var probe = sut.CheckHealthAsync(new HealthCheckContext());
        host.Clock.Advance(TimeSpan.FromSeconds(5));
        (await probe.WaitAsync(TimeSpan.FromSeconds(2))).Description.ShouldBe("Timeout");

        using var source = new CancellationTokenSource();
        var cancelled = sut.CheckHealthAsync(new HealthCheckContext(), source.Token);
        source.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);
        pending.SetResult(Result.Success());
        (await sut.CheckHealthAsync(new HealthCheckContext())).Status.ShouldBe(HealthStatus.Healthy);
    }

    /// <summary>Rejects undecodable bytes when a custom store incorrectly declares a text payload.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Text_InvalidEncoding</code></example>
    [Fact]
    public async Task Text_InvalidEncoding_DoesNotConvertToReplacementCharacters()
    {
        var record = new SecretRecord(new("key"), new byte[] { 0xff });
        await using var host = IntegrationTestHost.BuildHost(services => services.AddSecrets(s => s.WithInMemory([record])));
        var sut = host.Services.GetRequiredService<ISecretProvider>();

        SecretFailure.Code(await sut.GetAsync("key")).ShouldBe("SecretInvalidEncoding");
    }
}
