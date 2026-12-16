// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using System.Data.Common;
using BridgingIT.DevKit.Application.Auditing;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Primitives;

/// <summary>Proves the database gate with actual host startup and relational interceptors.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~NamedReadiness</code></example>
public abstract partial class RelationalSecretsTests
{
    /// <summary>Observes rejected and successful credentials without opening a Secrets context before readiness.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithAuditing_DatabaseGate</code></example>
    [Fact]
    public async Task WithAuditing_DatabaseGate_RecordsAttemptsWithoutEarlyDatabaseAccess()
    {
        // Arrange
        var readiness = new DatabaseReadyService();
        await using var sut = await this.StartAsync(readiness: readiness, wait: false, customize: builder =>
        {
            builder.Services.AddAuditing();
            builder.Services.AddSecrets(s => s.WithAuditing());
        });
        await using var scope = sut.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditContext>();
        Guid id;

        // Act
        await using (var execution = audit.BeginScope(options => options.Key("shipping.start")))
        {
            id = execution.AuditId;
            SecretFailure.Code(await sut.Provider.GetAsync("shipping")).ShouldBe("SecretsNotReady");
            SecretFailure.Code(await sut.Service.SetAsync("shipping", "early")).ShouldBe("SecretsNotReady");
            sut.Traffic.Snapshot().ShouldBe((0, 0, 0));

            readiness.SetReady(nameof(SecretsContext));
            await sut.Ready.Task.WaitAsync(Timeout);
            (await sut.Service.SetAsync("shipping", "ready")).IsSuccess.ShouldBeTrue();
            (await sut.Provider.GetAsync("shipping")).Value.Reveal().ShouldBe("ready");
            execution.Complete();
        }

        // Assert
        var record = (await sut.Services.GetRequiredService<IAuditingStorageProvider>().FindAsync(id)).Value;
        var actions = record.Actions.Where(action => action.Feature == "Secrets").ToArray();
        actions.Select(action => action.Key).ShouldBe(["secrets.get", "secrets.set", "secrets.set", "secrets.get"]);
        actions.Select(action => action.Details["secrets.result"].Data.GetString())
            .ShouldBe(["SecretsNotReady", "SecretsNotReady", "Success", "Success"]);
        actions[2].Details["secrets.version"].Data.GetString().ShouldBe(actions[3].Details["secrets.version"].Data.GetString());
    }

    /// <summary>Exercises each foreground entry point during a timeout, a fault and an unrelated readiness signal.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~NamedReadiness</code></example>
    [Fact]
    public async Task NamedReadiness_TimeoutFaultAndWrongContext_NoStoreWorkUntilReleased()
    {
        // Arrange
        var signal = new DatabaseReadyService();
        signal.SetReady("UnrelatedContext");
        var timeout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readiness = Substitute.For<IDatabaseReadyService>();
        readiness.IsReady(Arg.Any<string>()).Returns(c => signal.IsReady(c.Arg<string>()));
        readiness.IsFaulted(Arg.Any<string>()).Returns(c => signal.IsFaulted(c.Arg<string>()));
        readiness.WaitForReadyAsync(nameof(SecretsContext), cancellationToken: Arg.Any<CancellationToken>()).Returns(c =>
        {
            if (timeout.TrySetResult())
            {
                return Task.FromException(new TimeoutException());
            }

            if (signal.IsFaulted(nameof(SecretsContext)))
            {
                fault.TrySetResult();
            }

            return signal.WaitForReadyAsync(nameof(SecretsContext), cancellationToken: c.Arg<CancellationToken>());
        });
        await using var sut = await this.StartAsync(ef => ef.WithSeeds(seeds => seeds.Add("Shipping--ApiKey", "initial"))
            .WithConfigurationProvider(provider => provider.ReloadEvery(TimeSpan.FromMilliseconds(100))),
            readiness: readiness, wait: false);

        // Act
        await timeout.Task.WaitAsync(Timeout);
        await AssertBlockedAsync(sut);
        signal.SetFaulted(nameof(SecretsContext), "untrusted diagnostic");
        await fault.Task.WaitAsync(Timeout);
        await AssertBlockedAsync(sut);

        // Assert
        sut.Traffic.Snapshot().ShouldBe((0, 0, 0));
        signal.SetReady(nameof(SecretsContext));
        await sut.Ready.Task.WaitAsync(Timeout);
        sut.Configuration["Shipping:ApiKey"].ShouldBe("initial");
        (await sut.Provider.GetAsync("shipping--apikey")).Value.Reveal().ShouldBe("initial");
        SecretFailure.Code(await sut.Provider.GetAsync("never-queued")).ShouldBe("SecretMissing");
        (await sut.Provider.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        sut.Traffic.Contexts.ShouldBeGreaterThan(0);
        sut.Traffic.Connections.ShouldBeGreaterThan(0);
        sut.Traffic.Commands.ShouldBeGreaterThan(0);

        signal.SetFaulted(nameof(SecretsContext));
        var before = sut.Traffic.Snapshot();
        await AssertBlockedAsync(sut);
        sut.Traffic.Snapshot().ShouldBe(before);
        readiness.DidNotReceive().SetReady(Arg.Any<string>());
    }

    /// <summary>Verifies the same wait without seeds and cancellation of an outstanding wait on shutdown.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ShutdownDuringWait</code></example>
    [Fact]
    public async Task ShutdownDuringWait_EmptySeedConfiguration_StopsWithoutResolvingAContext()
    {
        // Arrange
        var readiness = new DatabaseReadyService();
        var sut = await this.StartAsync(ef => ef.WithSeeds().WithConfigurationProvider(), readiness: readiness, wait: false);

        // Act
        await AssertBlockedAsync(sut);
        await sut.DisposeAsync();
        readiness.SetReady(nameof(SecretsContext));

        // Assert
        sut.Ready.Task.IsCompleted.ShouldBeFalse();
        sut.Traffic.Snapshot().ShouldBe((0, 0, 0));
        await using var restarted = await this.StartAsync(ef => ef.WithConfigurationProvider(), readiness: readiness);
        (await restarted.Provider.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
    }

    /// <summary>Holds the initial transaction post-commit and checks exclusive access and one initial publication.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~PausedSeed</code></example>
    [Fact]
    public async Task PausedSeed_ValidAndInvalidEntries_PublishesOnceAfterPass()
    {
        // Arrange
        var pause = new PauseAfterCommit();
        await using var sut = await this.StartAsync(ef => ef.WithSeeds().WithConfigurationProvider(), wait: false, interceptor: pause,
            bootstrap: configuration =>
            {
                configuration["Secrets:Seeds:0:Key"] = "Shipping--ApiKey";
                configuration["Secrets:Seeds:0:Value"] = "initial";
                configuration["Secrets:Seeds:1:Key"] = "invalid";
                configuration["Secrets:Seeds:2:Key"] = "empty";
                configuration["Secrets:Seeds:2:Value"] = "";
                configuration["Secrets:Seeds:3:Key"] = "binary";
                configuration["Secrets:Seeds:3:Value"] = "AP8=";
                configuration["Secrets:Seeds:3:ContentType"] = "application/octet-stream";
            });
        await pause.Committed.Task.WaitAsync(Timeout);
        var before = sut.Traffic.Snapshot();
        var publications = 0;
        using var subscription = ChangeToken.OnChange(() => ((IConfigurationRoot)sut.Configuration).GetReloadToken(), () =>
        {
            if (sut.Configuration["Shipping:ApiKey"] is not null)
            {
                Interlocked.Increment(ref publications);
            }
        });

        // Act
        try
        {
            await AssertBlockedAsync(sut);
            sut.Traffic.Snapshot().ShouldBe(before);
        }
        finally
        {
            pause.Resume.TrySetResult();
        }

        // Assert
        await sut.Ready.Task.WaitAsync(Timeout);
        publications.ShouldBe(1);
        sut.Configuration["Shipping:ApiKey"].ShouldBe("initial");
        sut.Configuration["empty"].ShouldBe("");
        sut.Configuration["binary"].ShouldBeNull();
        (await sut.Provider.GetBinaryAsync("binary")).Value.Reveal().ShouldBe(new byte[] { 0, 255 });
        SecretFailure.Code(await sut.Provider.GetAsync("invalid")).ShouldBe("SecretMissing");
        (await sut.Provider.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        (await sut.Service.ListVersionsAsync("Shipping--ApiKey")).Value.Items.Count.ShouldBe(1);
    }

    /// <summary>Uses the existing schema directly when no readiness service is registered and recovers after a missing schema.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MissingSchema</code></example>
    [Fact]
    public async Task MissingSchema_NoReadinessService_RecoversWithoutCreatingTables()
    {
        // Arrange
        await using var db = this.OpenDatabase();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"__Secrets_Versions\"");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"__Secrets_Names\"");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"__Secrets_EncryptionKeys\"");
        await using var sut = await this.StartAsync(ef => ef.WithConfigurationProvider(), wait: false);

        // Act
        (await sut.Provider.CheckHealthAsync()).IsFailure.ShouldBeTrue();
        (await sut.Service.SetAsync("missing", "rejected")).IsFailure.ShouldBeTrue();
        sut.Configuration["missing"].ShouldBeNull();
        // Model the host's migration explicitly. SQLite can retain sqlite_sequence after the last user table is dropped.
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

        // Assert
        await sut.Ready.Task.WaitAsync(Timeout);
        (await sut.Provider.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        (await sut.Service.SetAsync("available", "ok")).IsSuccess.ShouldBeTrue();
        sut.Configuration["available"].ShouldBe("ok");
    }

    /// <summary>Withdraws readiness as a connection opens and verifies that the waiting query never executes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FaultDuringOpen</code></example>
    [Fact]
    public async Task FaultDuringOpen_StopsBeforeCommandAndAllowsRecovery()
    {
        var readiness = new DatabaseReadyService();
        readiness.SetReady(nameof(SecretsContext));
        var fault = new FaultAfterOpen(readiness);
        await using var sut = await this.StartAsync(ef => ef.WithVersionLimit(2), readiness: readiness, interceptor: fault);
        (await sut.Service.SetAsync("shipping", "ready")).IsSuccess.ShouldBeTrue();
        var reads = sut.Traffic.Reads.Count;
        fault.Armed = true;

        var result = await sut.Service.GetInfoAsync("shipping");

        SecretFailure.Code(result).ShouldBe("SecretsNotReady");
        sut.Traffic.Reads.Count.ShouldBe(reads);
        await AssertBlockedAsync(sut);
        readiness.SetReady(nameof(SecretsContext));
        (await sut.Service.GetInfoAsync("shipping")).IsSuccess.ShouldBeTrue();
    }

    /// <summary>Withdraws readiness after the name update to verify that the pending version and pruning roll back.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FaultDuringWrite</code></example>
    [Fact]
    public async Task FaultDuringWrite_AfterNameUpdate_RollsBackBeforeInsertingVersion()
    {
        // Arrange
        var readiness = new DatabaseReadyService();
        readiness.SetReady(nameof(SecretsContext));
        var fault = new FaultAfterSave(readiness);
        await using var sut = await this.StartAsync(ef => ef.WithVersionLimit(1), readiness: readiness, interceptor: fault);
        var original = (await sut.Service.SetAsync("key", "original")).Value;

        // Act
        fault.Armed = true;
        var write = await sut.Service.SetAsync("key", "discarded", expectedRevision: original.Revision);

        // Assert
        SecretFailure.Code(write).ShouldBe("SecretsNotReady");
        var before = sut.Traffic.Snapshot();
        SecretFailure.Code(await sut.Provider.GetAsync("key")).ShouldBe("SecretsNotReady");
        sut.Traffic.Snapshot().ShouldBe(before);
        readiness.SetReady(nameof(SecretsContext));
        (await sut.Provider.GetAsync("key")).Value.Reveal().ShouldBe("original");
        (await sut.Service.ListVersionsAsync("key")).Value.Items.Single().Revision.ShouldBe(original.Revision);
        (await sut.Service.SetAsync("key", "recovered", expectedRevision: original.Revision)).Value.Version.ShouldBe("2");
        (await sut.Service.ListVersionsAsync("key")).Value.Items.Single().Version.ShouldBe("2");
    }

    private static async Task AssertBlockedAsync(TestHost sut)
    {
        const string Name = "Shipping--ApiKey";
        static async Task CheckAsync<T>(Task<Result<T>> call) =>
            SecretFailure.Code(await call).ShouldBe("SecretsNotReady");

        await Task.WhenAll(
            CheckAsync(sut.Provider.GetAsync(Name)),
            CheckAsync(sut.Repository.ReadKeyAsync(default)),
            CheckAsync(sut.Services.GetRequiredService<ISecretEncryptionService>().EncryptAsync("value", "field")),
            CheckAsync(sut.Services.GetRequiredService<ISecretEncryptionService>().DecryptAsync("value", "field")),
            CheckAsync(sut.Provider.GetBinaryAsync(Name)),
            CheckAsync(sut.Provider.GetDisplayValueAsync(Name, "1")),
            CheckAsync(sut.Provider.GetValueAsync(Name, refresh: true)),
            CheckAsync(sut.Service.GetInfoAsync(Name)),
            CheckAsync(sut.Service.RefreshAsync(Name)),
            CheckAsync(sut.Service.ListAsync()),
            CheckAsync(sut.Service.ListDeletedAsync()),
            CheckAsync(sut.Service.ListVersionsAsync(Name)),
            CheckAsync(sut.Service.GetEncryptionSummaryAsync()),
            CheckAsync(sut.Service.SetAsync("never-queued", "discard")),
            CheckAsync(sut.Service.DeleteAsync(Name)),
            CheckAsync(sut.Service.DisableAsync(Name)),
            CheckAsync(sut.Service.EnableAsync(Name)),
            CheckAsync(sut.Service.RestoreVersionAsync(Name, "1")),
            CheckAsync(sut.Service.RecoverAsync(Name)),
            CheckAsync(sut.Service.ReEncryptAllAsync()),
            CheckAsync(sut.Repository.ListExpiringAsync(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), 10)),
            CheckAsync(sut.Repository.SweepAsync(DateTimeOffset.UtcNow, 10, default)),
            CheckAsync(sut.Repository.ReadBatchAsync(null, 10, default)))
            .WaitAsync(TimeSpan.FromSeconds(3));
        var health = await sut.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(x => x.Name == "Secrets");
        health.Entries.Single().Value.Status.ShouldBe(HealthStatus.Unhealthy);
        SecretFailure.Code(await sut.Provider.CheckHealthAsync()).ShouldBe("SecretsNotReady");
        ((IConfigurationRoot)sut.Configuration).Reload();
        sut.Configuration["Shipping:ApiKey"].ShouldBeNull();
    }

    private sealed class FaultAfterSave(DatabaseReadyService readiness) : SaveChangesInterceptor
    {
        public bool Armed;

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (this.Armed)
            {
                this.Armed = false;
                readiness.SetFaulted(nameof(SecretsContext));
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class FaultAfterOpen(DatabaseReadyService readiness) : DbConnectionInterceptor
    {
        public bool Armed;

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (this.Armed)
            {
                this.Armed = false;
                readiness.SetFaulted(nameof(SecretsContext));
            }

            return Task.CompletedTask;
        }
    }

    private sealed class PauseAfterCommit : DbTransactionInterceptor
    {
        public readonly TaskCompletionSource Committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (this.Committed.TrySetResult())
            {
                await this.Resume.Task.WaitAsync(Timeout, cancellationToken);
            }
        }
    }
}
