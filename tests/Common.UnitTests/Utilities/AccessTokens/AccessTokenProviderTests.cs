// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

/// <summary>Exercises the host-local cache, registration precedence, deadlines, redaction and local readiness.</summary>
/// <example><code>dotnet test --filter IntegrationPhase=04</code></example>
[Trait("IntegrationPhase", "04")]
public sealed class AccessTokenProviderTests
{
    /// <summary>Proves a new host and invalidation never extend a configured token's deadline.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_FixedTokenRestart_PreservesAbsoluteExpiration</code></example>
    [Fact]
    public async Task GetAsync_FixedTokenRestart_PreservesAbsoluteExpiration()
    {
        var issuedAt = DateTimeOffset.UtcNow;
        var configuration = new ConfigurationManager
        {
            ["AccessTokens:shipping:IssuedAt"] = issuedAt.ToString("O"),
            ["AccessTokens:shipping:Lifetime"] = "00:30:00",
            ["AccessTokens:shipping:Token"] = "first-fixed",
            ["AccessTokens:invalid:Lifetime"] = "00:30:00",
            ["AccessTokens:invalid:Token"] = "unanchored"
        };
        for (var index = 0; index < 2; index++)
        {
            await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(configuration));
            host.Clock.Advance(TimeSpan.FromMinutes(index * 10));
            var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
            var current = await sut.GetAsync("SHIPPING");
            current.IsSuccess.ShouldBeTrue();
            current.Value.ExpiresAt.ShouldBe(issuedAt.AddMinutes(30));
            current.Value.ToString().ShouldNotContain(current.Value.Value);
            JsonSerializer.Serialize(current.Value, new JsonSerializerOptions { IncludeFields = true }).ShouldNotContain(current.Value.Value);
            configuration["AccessTokens:shipping:Token"] = "replacement";
            (await sut.InvalidateAsync("shipping")).IsSuccess.ShouldBeTrue();
            var renewed = await sut.GetRequiredAsync("shipping");
            renewed.Value.ShouldBe("replacement");
            renewed.ExpiresAt.ShouldBe(issuedAt.AddMinutes(30));
            Failure(await sut.GetAsync("invalid")).ShouldBe("ConfigurationError");
            host.Clock.Advance(TimeSpan.FromMinutes(31));
            Failure(await sut.GetAsync("shipping")).ShouldBe("Expired");
        }
    }

    /// <summary>Confirms disabled and invalid registrations do no work, including during health checks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_DisabledOrInvalid_DistinguishesUnknownWithoutInvokingSources</code></example>
    [Fact]
    public async Task GetAsync_DisabledOrInvalid_DistinguishesUnknownWithoutInvokingSources()
    {
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens => tokens
            .WithHealthChecks()
            .Add("off", t => t.Enabled(false).WithBackgroundRenewal().WithTimeout(TimeSpan.Zero).FromFactory((_, _) =>
            {
                calls++;
                throw new InvalidOperationException();
            }))
            .Add("invalid", t => t.WithTokenEndpoint("bad").WithAuthority("https://id.example.com"))
            .Add("optional", t => t.Optional().WithAuthority("https://id.example.com"))));
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        Failure(await sut.GetAsync("off")).ShouldBe("Disabled");
        Failure(await sut.RenewAsync("off")).ShouldBe("Disabled");
        Failure(await sut.GetAsync("unknown")).ShouldBe("UnknownRegistration");
        Failure(await sut.GetAsync("invalid")).ShouldBe("ConfigurationError");
        sut.GetStatus("off").Value.Health.ShouldBeNull();
        sut.GetStatus("optional").Value.Health.ShouldBe(HealthStatus.Degraded);
        sut.GetStatus("invalid").Value.Health.ShouldBe(HealthStatus.Unhealthy);
        var health = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        health.Entries["AccessTokens"].Status.ShouldBe(HealthStatus.Unhealthy);
        calls.ShouldBe(0);
    }

    /// <summary>Ensures explicit fluent flags and a selected factory displace incompatible configuration in either order.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_SourceSelection_AppliesOnlyEffectiveSettings</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetAsync_SourceSelection_AppliesOnlyEffectiveSettings(bool codeFirst)
    {
        var configuration = new ConfigurationManager
        {
            ["AccessTokens:shipping:Source"] = "OAuth",
            ["AccessTokens:shipping:Authority"] = "invalid",
            ["AccessTokens:shipping:ClientSecretFromSecrets"] = "unused",
            ["AccessTokens:shipping:IgnoreServerCertificateValidation"] = "true",
            ["AccessTokens:shipping:BackgroundRenewal"] = "true",
            ["AccessTokens:shipping:Scopes:0"] = "wrong"
        };
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            void Configure() => services.AddAccessTokens(tokens => tokens.Add("SHIPPING", token => token
                .WithScopes("shipping.read").WithBackgroundRenewal(false)
                .FromFactory((_, scopes, _) => Task.FromResult(Result<AccessToken>.Success(new AccessToken(scopes.Single()))))
                .WithLifetime(TimeSpan.FromMinutes(10))));

            if (codeFirst) { Configure(); }

            services.AddAccessTokens(configuration);
            if (!codeFirst) { Configure(); }
        });

        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        var status = sut.GetAll().Value.Single();
        status.Health.ShouldBeNull();
        status.BackgroundRenewal.ShouldBeFalse();
        status.IgnoreServerCertificateValidation.ShouldBeFalse();
        host.Services.GetServices<SecretConsumer>().ShouldBeEmpty();
        var token = await sut.GetRequiredAsync("shipping");
        token.Reveal().ShouldBe("shipping.read");
        token.ExpiresAt.ShouldBe(host.Clock.GetUtcNow().AddMinutes(10));
    }

    /// <summary>Ensures disagreement between modules produces a stable registration error in both orders.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_CompetingScopes_RejectsBothOrders</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetAsync_CompetingScopes_RejectsBothOrders(bool reverse)
    {
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            var names = new[] { "shipping.read", "shipping.write" };
            foreach (var scope in reverse ? names.Reverse() : names)
            {
                services.AddAccessTokens(tokens => tokens.Add("shipping", token => token
                    .WithScopes(scope).FromConfiguration("Partner:Token").WithExpiresAt(DateTimeOffset.MaxValue)));
            }
        });
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        Failure(await sut.GetAsync("shipping")).ShouldBe("ConfigurationError");
        host.Events.Count(e => e.Level == LogLevel.Error).ShouldBe(1);
    }

    /// <summary>Joins a single renewal from ten concurrent callers and detaches one cancelled wait.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_RenewalWindow_SharesAttemptDespiteCallerCancellation</code></example>
    [Fact]
    public async Task GetAsync_RenewalWindow_SharesAttemptDespiteCallerCancellation()
    {
        var calls = 0;
        var pending = new TaskCompletionSource<Result<AccessToken>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens => tokens.Add("shipping",
            token => token.WithLifetime(TimeSpan.FromHours(2)).FromFactory((_, ct) => Interlocked.Increment(ref calls) == 1
                ? Task.FromResult(Result<AccessToken>.Success(new AccessToken("original"))) : pending.Task.WaitAsync(ct)))));
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        var original = await sut.GetRequiredAsync("shipping");
        host.Clock.Advance(TimeSpan.FromMinutes(114));
        (await sut.GetRequiredAsync("shipping")).ShouldBeSameAs(original);
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        using var cancellation = new CancellationTokenSource();
        var cancelled = sut.GetAsync("shipping", cancellation.Token);
        var waiters = Enumerable.Range(1, 9).Select(_ => sut.GetAsync("SHIPPING")).ToArray();
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);
        pending.SetResult(new AccessToken("updated"));
        var results = await Task.WhenAll(waiters);
        results.All(r => r.IsSuccess && r.Value.Value == "updated").ShouldBeTrue();
        calls.ShouldBe(2);
        sut.GetStatus("shipping").Value.History.Count.ShouldBe(2);
        host.Events.Count(e => e.Text.Contains("Started renew")).ShouldBe(1);
        host.Events.Count(e => e.Text.Contains("Completed renew")).ShouldBe(1);
    }

    /// <summary>Keeps a still-valid token during renewal backoff, then stops at expiration and supports forced recovery.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_FailedRenewal_UsesFallbackOnlyUntilExpiration</code></example>
    [Theory]
    [InlineData(true, HealthStatus.Unhealthy)]
    [InlineData(false, HealthStatus.Degraded)]
    public async Task GetAsync_FailedRenewal_UsesFallbackOnlyUntilExpiration(bool required, HealthStatus expiredStatus)
    {
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens => tokens.Add("shipping", t => t
            .Required(required).WithLifetime(TimeSpan.FromSeconds(10)).FromFactory((_, _) => Task.FromResult(++calls switch
            {
                1 => Result<AccessToken>.Success(new AccessToken("original")),
                2 or 3 => Result<AccessToken>.Failure("sensitive provider detail"),
                _ => Result<AccessToken>.Success(new AccessToken("replacement"))
            })))));
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        var original = await sut.GetRequiredAsync("shipping");
        host.Clock.Advance(TimeSpan.FromSeconds(9));
        (await sut.GetRequiredAsync("shipping")).ShouldBeSameAs(original);
        (await sut.GetRequiredAsync("shipping")).ShouldBeSameAs(original);
        calls.ShouldBe(2);
        sut.GetStatus("shipping").Value.Health.ShouldBe(HealthStatus.Degraded);
        sut.GetStatus("shipping").Value.RetryAt.ShouldBe(host.Clock.GetUtcNow().AddSeconds(1));
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        Failure(await sut.GetAsync("shipping")).ShouldBe("SourceFailure");
        Failure(await sut.GetAsync("shipping")).ShouldBe("SourceFailure");
        sut.GetStatus("shipping").Value.RetryAt.ShouldBe(host.Clock.GetUtcNow().AddSeconds(2));
        sut.GetStatus("shipping").Value.Health.ShouldBe(expiredStatus);
        calls.ShouldBe(3);
        (await sut.RenewAsync("shipping")).Value.Value.ShouldBe("replacement");
        var recovered = sut.GetStatus("shipping").Value;
        recovered.Health.ShouldBe(HealthStatus.Healthy);
        recovered.RetryAt.ShouldBeNull();
        host.Events.Count(e => e.Text.Contains("Recovered")).ShouldBe(1);
        host.Events.Any(e => e.Text.Contains("sensitive")).ShouldBeFalse();
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var idle = sut.GetStatus("shipping").Value;
        idle.State.ShouldBe("Expired");
        idle.Health.ShouldBeNull();
        calls.ShouldBe(4);
    }

    /// <summary>Protects publication when the old source returns after invalidation and a new successful request.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InvalidateAsync_LateCompletion_DoesNotReplaceCurrentGeneration</code></example>
    [Fact]
    public async Task InvalidateAsync_LateCompletion_DoesNotReplaceCurrentGeneration()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens => tokens.Add("shipping", token => token
            .WithLifetime(TimeSpan.FromHours(1)).FromFactory(async (_, ct) =>
            {
                if (Interlocked.Increment(ref calls) != 1) { return new AccessToken("current"); }

                started.SetResult();
                await release.Task.WaitAsync(ct);
                return new AccessToken("obsolete");
            }))));
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        var pending = sut.GetAsync("shipping");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        (await sut.InvalidateAsync("shipping")).IsSuccess.ShouldBeTrue();
        var current = await sut.GetRequiredAsync("shipping");
        release.SetResult();
        Failure(await pending).ShouldBe("Invalidated");
        current.Value.ShouldBe("current");
        (await sut.GetRequiredAsync("shipping")).ShouldBeSameAs(current);
    }

    /// <summary>Enforces the source budget even if the source ignores cancellation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_StalledSource_ExpiresAfterThirtySeconds</code></example>
    [Fact]
    public async Task GetAsync_StalledSource_ExpiresAfterThirtySeconds()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Result<AccessToken>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens => tokens.Add("shipping", token => token.FromFactory((_, _) =>
        {
            started.SetResult();
            return release.Task;
        }))));
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        var pending = sut.GetAsync("shipping");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Clock.Advance(TimeSpan.FromSeconds(30));
        Failure(await pending.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("Timeout");
        release.SetResult(new AccessToken("late", host.Clock.GetUtcNow().AddHours(1)));
        sut.GetStatus("shipping").Value.IsUsable.ShouldBeFalse();
        sut.GetStatus("shipping").Value.Health.ShouldBe(HealthStatus.Unhealthy);
    }

    /// <summary>Stops a recursive dependency before its own acquisition task could be joined.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_SourceReentry_ReturnsCircularDependencyWithoutRetry</code></example>
    [Fact]
    public async Task GetAsync_SourceReentry_ReturnsCircularDependencyWithoutRetry()
    {
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens => tokens.Add("shipping", token => token.FromFactory((sp, ct) =>
        {
            calls++;
            return sp.GetRequiredService<IAccessTokenProvider>().GetAsync("SHIPPING", ct);
        }))));
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        Failure(await sut.GetAsync("shipping").WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("CircularDependency");
        Failure(await sut.GetAsync("shipping")).ShouldBe("CircularDependency");
        calls.ShouldBe(1);
        host.Events.Count(e => e.Level == LogLevel.Error).ShouldBe(1);
    }

    /// <summary>Proactive work ignores unused and nonparticipating registrations.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RenewDueAsync_OnlyActiveOptIn_RenewsWithoutAConsumer</code></example>
    [Fact]
    public async Task RenewDueAsync_OnlyActiveOptIn_RenewsWithoutAConsumer()
    {
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens =>
        {
            foreach (var name in new[] { "active", "lazy", "unused" })
            {
                tokens.Add(name, t => t.WithBackgroundRenewal(name != "lazy").WithLifetime(TimeSpan.FromMinutes(1))
                    .FromFactory((_, _) => Task.FromResult(Result<AccessToken>.Success(new AccessToken($"value-{++calls}")))));
            }
        }));
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        await sut.RenewDueAsync(default);
        calls.ShouldBe(0);
        await sut.GetAsync("active");
        await sut.GetAsync("lazy");
        host.Clock.Advance(TimeSpan.FromSeconds(54));
        await sut.RenewDueAsync(default);
        calls.ShouldBe(3);
        sut.GetStatus("active").Value.History.Count.ShouldBe(2);
        sut.GetStatus("unused").Value.History.ShouldBeEmpty();
        sut.GetStatus("lazy").Value.History.Count.ShouldBe(1);
    }

    /// <summary>Creates a scoped source only on demand and preserves the issuer's absolute expiration.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_ScopedProvider</code></example>
    [Fact]
    public async Task GetAsync_ScopedProvider_PrefersIssuerExpiryAndDisposesScope()
    {
        var creations = 0;
        var disposals = 0;
        var expiry = DateTimeOffset.UtcNow.AddMinutes(2);
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddScoped(_ =>
            {
                creations++;
                return new ScopedSource(expiry, () => disposals++);
            });
            services.AddAccessTokens(tokens => tokens.Add("shipping", t => t.WithScopes("shipping.read")
                .WithLifetime(TimeSpan.FromHours(1)).FromProvider<ScopedSource>()));
        });

        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        creations.ShouldBe(0);
        var first = await sut.GetRequiredAsync("shipping");
        first.Value.ShouldBe("shipping.read");
        first.ExpiresAt.ShouldBe(expiry);
        (await sut.GetRequiredAsync("shipping")).ShouldBeSameAs(first);
        creations.ShouldBe(1);
        disposals.ShouldBe(1);
        (await sut.RenewAsync("shipping")).Value.ExpiresAt.ShouldBe(expiry);
        creations.ShouldBe(2);
        disposals.ShouldBe(2);
    }

    private static string Failure(Result<AccessToken> result)
    {
        result.IsFailure.ShouldBeTrue();
        result.Value.ShouldBeNull();
        return result.Errors.Single().ShouldBeOfType<IntegrationError>().Code;
    }

    private sealed class ScopedSource(DateTimeOffset expiry, Action dispose) : IAccessTokenSource, IAsyncDisposable
    {
        Task<Result<AccessToken>> IAccessTokenSource.AcquireAsync(IReadOnlyList<string> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(Result<AccessToken>.Success(new AccessToken(scopes.Single(), expiry)));

        ValueTask IAsyncDisposable.DisposeAsync()
        {
            dispose();
            return ValueTask.CompletedTask;
        }
    }
}
