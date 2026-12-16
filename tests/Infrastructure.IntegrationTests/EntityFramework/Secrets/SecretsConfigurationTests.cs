// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises EF configuration binding, independent updates and bootstrap policy.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ConfigurationImport</code></example>
public abstract partial class RelationalSecretsTests
{
    /// <summary>Keeps the host running when an immutable configuration root cannot accept the source.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ImmutableRoot</code></example>
    [Fact]
    public async Task WithConfigurationProvider_ImmutableRoot_ReportsConfigurationErrorWithoutOpeningStore()
    {
        // Arrange
        var root = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var resolutions = 0;
        builder.Services.AddDbContext<SecretsContext>(_ => Interlocked.Increment(ref resolutions));
        builder.Services.AddSecrets(s => s.WithEntityFramework<SecretsContext>(root, ef => ef
            .WithSeeds(seeds => seeds.Add("key", "initial")).WithConfigurationProvider()));
        using var sut = builder.Build();

        // Act
        await sut.StartAsync();
        var outcome = await sut.Services.GetRequiredService<ISecretProvider>().CheckHealthAsync();
        await sut.StopAsync();

        // Assert
        SecretFailure.Code(outcome).ShouldBe("ConfigurationError");
        sut.Services.GetRequiredService<SecretStatusProvider>().GetStatus().ConfigurationError.ShouldBeTrue();
        resolutions.ShouldBe(0);
    }

    /// <summary>Verifies collision handling, nested arrays, eligibility, local changes and ordinary provider precedence.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ConfigurationImport</code></example>
    [Fact]
    public async Task ConfigurationImport_ConflictingNames_WithdrawsOnlyTheAmbiguousPath()
    {
        // Arrange
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var sut = await this.StartAsync(ef => ef.WithSeeds(seeds => seeds
            .Add("Shipping--ApiKey", "sensitive")
            .Add("shipping:apikey", "alias")
            .Add("Shipping--Carriers--0--ApiKey", "  whitespace  ")
            .Add("Shipping--Carriers--1--ApiKey", "two")
            .Add("my-key", "single")
            .Add("override", "database")
            .Add("invalid----path", "invalid")
            .Add("binary", new byte[] { 0, 255 })).WithConfigurationProvider(),
            bootstrap: c => c["shipping:apikey"] = "earlier", clock: clock,
            customize: builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string> { ["override"] = "later" }));
        var before = sut.Traffic.Snapshot();

        // Act
        var configuration = sut.Configuration;
        configuration["shipping:apikey"].ShouldBe("earlier");
        configuration["my-key"].ShouldBe("single");
        configuration["binary"].ShouldBeNull();
        configuration["override"].ShouldBe("later");
        configuration["invalid::path"].ShouldBeNull();
        var carriers = configuration.GetSection("Shipping:Carriers").Get<Dictionary<string, string>[]>();
        carriers.Select(c => c["ApiKey"]).ShouldBe(["  whitespace  ", "two"]);
        sut.Traffic.Snapshot().ShouldBe(before);
        (await sut.Service.DisableAsync("shipping:apikey")).IsSuccess.ShouldBeTrue();

        // Assert
        configuration["Shipping:ApiKey"].ShouldBe("sensitive");
        (await sut.Service.EnableAsync("shipping:apikey")).IsSuccess.ShouldBeTrue();
        configuration["Shipping:ApiKey"].ShouldBe("earlier");
        (await sut.Service.DeleteAsync("shipping:apikey")).IsSuccess.ShouldBeTrue();
        configuration["Shipping:ApiKey"].ShouldBe("sensitive");
        (await sut.Service.RecoverAsync("shipping:apikey")).IsSuccess.ShouldBeTrue();
        configuration["Shipping:ApiKey"].ShouldBe("earlier");
        configuration["config-only"] = "local";
        (await sut.Service.GetInfoAsync("config-only")).IsFailure.ShouldBeTrue();
        (await sut.Service.ListVersionsAsync("my-key")).Value.Items.Count.ShouldBe(1);
        (await sut.Service.SetAsync("my-key", "soon", expiresAt: clock.GetUtcNow().AddMinutes(1))).IsSuccess.ShouldBeTrue();
        (await sut.Repository.ListExpiringAsync(clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(2), 5))
            .Value.Items.Single().Name.ShouldBe("my-key");
        configuration["my-key"].ShouldBe("soon");
        clock.Advance(TimeSpan.FromMinutes(1));
        configuration["my-key"].ShouldNotBe("soon");
        SecretFailure.Code(await sut.Provider.GetAsync("my-key")).ShouldBe("SecretExpired");
        (await sut.Service.SetAsync("my-key", "replacement")).IsSuccess.ShouldBeTrue();
        configuration["my-key"].ShouldBe("replacement");
        sut.Traffic.Reads.Last().ShouldContain("ConfigurationPath");
    }

    /// <summary>Checks manual reload, opt-in polling, prefix filtering and options notification on a second host.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ConfigurationReload</code></example>
    [Fact]
    public async Task ConfigurationReload_AnotherHostWrites_UpdatesFilteredSnapshotAndMonitoredOptions()
    {
        // Arrange
        await using var writer = await this.StartAsync(ef => ef.WithSeeds(seeds => seeds
            .Add("Shipping--ApiKey", "old").Add("Shipping--File", new byte[] { 99 }).Add("other", "hidden")));
        writer.Configuration["Shipping:ApiKey"].ShouldBeNull();
        await using var manual = await this.StartAsync(ef => ef.WithConfigurationProvider(p => p.WithPrefix("SHIPPING--")));
        await using var sut = await this.StartAsync(ef => ef.WithConfigurationProvider(p =>
                p.WithPrefix("shipping--").ReloadEvery(TimeSpan.FromMilliseconds(250))),
            customize: builder => builder.Services.Configure<ShippingOptions>(builder.Configuration.GetSection("Shipping")));
        var monitor = sut.Services.GetRequiredService<IOptionsMonitor<ShippingOptions>>();
        monitor.CurrentValue.ApiKey.ShouldBe("old");
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = monitor.OnChange(value =>
        {
            if (value.ApiKey == "new")
            {
                changed.TrySetResult();
            }
        });
        var before = manual.Traffic.Snapshot();

        // Act
        (await writer.Service.SetAsync("Shipping--ApiKey", "new")).IsSuccess.ShouldBeTrue();
        await changed.Task.WaitAsync(Timeout);
        manual.Configuration["Shipping:ApiKey"].ShouldBe("old");
        manual.Traffic.Snapshot().ShouldBe(before);
        ((IConfigurationRoot)manual.Configuration).Reload();

        // Assert
        monitor.CurrentValue.ApiKey.ShouldBe("new");
        manual.Configuration["Shipping:ApiKey"].ShouldBe("new");
        manual.Configuration["Shipping:File"].ShouldBeNull();
        manual.Configuration["other"].ShouldBeNull();
        (await manual.Provider.GetAsync("other")).Value.Reveal().ShouldBe("hidden");
    }

    /// <summary>Verifies encryption binding, blank development placeholders and rejected settings before any database access.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptionBootstrap</code></example>
    [Fact]
    public async Task EncryptionBootstrap_BlankMalformedAndMissingKeys_EnforcesSelectedPolicy()
    {
        // Arrange
        static void Configure(ConfigurationManager configuration)
        {
            configuration["Secrets:Encryption:ActiveKeyId"] = "active";
            configuration["Secrets:Encryption:Keys:active"] = " ";
        }

        // Act
        await using var development = await this.StartAsync(ef => ef.WithEncryption(), bootstrap: Configure);
        (await development.Service.SetAsync("test", "plain")).IsSuccess.ShouldBeTrue();
        (await development.Service.GetEncryptionSummaryAsync()).Value.Plaintext.ShouldBe(1);
        await using var required = await this.StartAsync(ef => ef.WithEncryption(true), bootstrap: Configure, wait: false);
        await using var enabled = await this.StartAsync(ef => ef.WithEncryption(), bootstrap: c =>
        {
            Configure(c);
            c["Secrets:Encryption:Enabled"] = "true";
        }, wait: false);
        await using var malformed = await this.StartAsync(ef => ef.WithEncryption().WithSeeds(s => s.Add("test", "wrong")), wait: false,
            bootstrap: c =>
            {
                Configure(c);
                c["Secrets:Encryption:Keys:active"] = "not-a-key";
            });

        // Assert
        foreach (var sut in new[] { required, enabled, malformed })
        {
            SecretFailure.Code(await sut.Provider.GetAsync("test")).ShouldBe("ConfigurationError");
            (await sut.Provider.CheckHealthAsync()).IsFailure.ShouldBeTrue();
            sut.Traffic.Snapshot().ShouldBe((0, 0, 0));
        }

        var bytes = Enumerable.Repeat((byte)42, 32).ToArray();
        await using (var configured = await this.StartAsync(ef => ef.WithEncryption().WithSeeds(s => s.Add("test-2", "encrypted")),
            bootstrap: c =>
            {
                Configure(c);
                c["Secrets:Encryption:Keys:active"] = Convert.ToBase64String(bytes);
            }))
        {
            (await configured.Service.GetEncryptionSummaryAsync()).Value.ByKey["active"].ShouldBe(1);
        }

        await using var code = await this.StartAsync(ef => ef.WithEncryption(true, "active",
            new Dictionary<string, byte[]> { ["active"] = bytes }));
        (await code.Provider.GetAsync("test-2")).Value.Reveal().ShouldBe("encrypted");
    }

    /// <summary>Receives a credential through the options monitor used in the configuration test.</summary>
    /// <example><code>var key = monitor.CurrentValue.ApiKey;</code></example>
    public sealed class ShippingOptions
    {
        /// <summary>Gets or sets the currently bound test value.</summary>
        /// <example><code>var key = options.ApiKey;</code></example>
        public string ApiKey { get; set; }
    }
}
