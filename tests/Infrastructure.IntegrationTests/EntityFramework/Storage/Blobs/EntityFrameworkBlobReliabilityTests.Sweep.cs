// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Data.Common;
using System.Transactions;
using Application.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

public sealed partial class EntityFrameworkBlobReliabilityTests
{
    /// <summary>Detaches a failed candidate if its new expiry causes discovery to return it again.</summary>
    /// <example><code>await tests.SweepExpiredAsync_WithRediscoveredCandidate_DetachesBeforeNextSave();</code></example>
    [Fact]
    public Task SweepExpiredAsync_WithRediscoveredCandidate_DetachesBeforeNextSave()
    {
        var fault = new BlobSaveFault();
        var reschedule = new SweepRollbackProbe();
        return StorageReliabilityDatabase.RunAsync("postgres", async (services, connectionString) =>
        {
            var client = CreateClient(services);
            var sut = CreateProvider(services);
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(10);
            var blocked = new BlobKey("rediscover", "blocked");
            var later = new BlobKey("rediscover", "later");
            await UploadAsync(client, blocked, [1], expiresAt: cutoff.AddMinutes(-3));
            await UploadAsync(client, later, [2], expiresAt: cutoff.AddMinutes(-1));
            fault.BlockedDelete = blocked;
            reschedule.AfterRollback = async cancellationToken =>
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var update = connection.CreateCommand();
                update.CommandText = """UPDATE "__Storage_Blobs" SET "ExpiresAt" = @expiry WHERE "Container" = @container AND "Name" = @name""";
                update.Parameters.AddWithValue("expiry", cutoff.AddMinutes(-2));
                update.Parameters.AddWithValue("container", blocked.Container);
                update.Parameters.AddWithValue("name", blocked.Name);
                (await update.ExecuteNonQueryAsync(cancellationToken)).ShouldBe(1);
            };

            var result = Value(await sut.SweepExpiredAsync(new BlobRetentionSweepRequest
            {
                ExpiresOnOrBefore = cutoff, BatchSize = 1, MaxBatches = 3
            }));

            result.BatchCount.ShouldBe(3);
            result.SkippedCount.ShouldBe(1);
            result.DeletedKeys.ShouldBe([later]);
            fault.BlockedDeleteAttempts.ShouldBe(1);
            fault.LaterSaveTrackedBlockedOwner.ShouldBeFalse();
        }, interceptors: [fault, reschedule]);
    }

    /// <summary>Runs concurrent sweeps on fresh rows and checks that physical deletions are unique.</summary>
    /// <example><code>await tests.SweepExpiredAsync_ConcurrentSweepers_FinishWithoutReadDeadlock("sqlserver", 10);</code></example>
    [Theory]
    [InlineData("sqlserver", 10)]
    [InlineData("postgres", 1)]
    [InlineData("sqlite", 1)]
    public Task SweepExpiredAsync_ConcurrentSweepers_FinishWithoutReadDeadlock(string engine, int repetitions) =>
        StorageReliabilityDatabase.RunAsync(engine, async (services, _) =>
        {
            var client = CreateClient(services);
            var sut = CreateProvider(services);
            var other = CreateProvider(services);
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(10);
            var request = new BlobRetentionSweepRequest { ExpiresOnOrBefore = cutoff, BatchSize = 5, MaxBatches = 4 };
            var failures = new List<string>();
            for (var repetition = 0; repetition < repetitions; repetition++)
            {
                var keys = Enumerable.Range(0, 12).Select(index => new BlobKey("overlap", $"{repetition}/{index}")).ToArray();
                foreach (var key in keys)
                {
                    await UploadAsync(client, key, [1], expiresAt: cutoff.AddMinutes(-1));
                }

                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var first = Task.Run(async () => { await start.Task; return await sut.SweepExpiredAsync(request); });
                var second = Task.Run(async () => { await start.Task; return await other.SweepExpiredAsync(request); });
                start.SetResult();
                var outcomes = await Task.WhenAll(first, second);
                foreach (var failed in outcomes.Where(result => result.IsFailure))
                {
                    if (engine != "sqlite" || !failed.Errors.Any() ||
                        failed.Errors.Any(error => error is not BlobStoreProviderError { IsTransient: true }))
                    {
                        failures.AddRange(failed.Errors.Select(error => $"Run {repetition + 1}: {error.Message}"));
                    }
                }

                var cleanup = Value(await sut.SweepExpiredAsync(request));
                var removed = outcomes.Where(result => result.IsSuccess).SelectMany(result => result.Value.DeletedKeys)
                    .Concat(cleanup.DeletedKeys).ToArray();
                removed.Distinct().Count().ShouldBe(removed.Length);
                Value(await sut.SweepExpiredAsync(request)).DeletedKeys.ShouldBeEmpty();
                foreach (var key in keys)
                {
                    Value(await client.ExistsAsync(key)).ShouldBeFalse();
                }
            }

            failures.ShouldBeEmpty();
            this.output.WriteLine($"{engine}: {repetitions} sweeper pairs, {failures.Count} unexpected errors.");
        });

    /// <summary>Separates SQL Server candidate discovery from a row lock held by a writer.</summary>
    /// <example><code>await tests.SweepExpiredAsync_WithLockedCandidate_DiscoversBeforeWriterReleases();</code></example>
    [Fact]
    public Task SweepExpiredAsync_WithLockedCandidate_DiscoversBeforeWriterReleases()
    {
        var lease = new LeaseCommandProbe();
        return StorageReliabilityDatabase.RunAsync("sqlserver", async (services, connectionString) =>
        {
            await SetReadCommittedSnapshotAsync(connectionString, enabled: false);
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(10);
            var key = new BlobKey("locked", "due");
            await UploadAsync(CreateClient(services), key, [1], expiresAt: cutoff.AddMinutes(-1));
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = (SqlTransaction)transaction;
            command.CommandText = "UPDATE [__Storage_Blobs] SET [ExpiresAt] = DATEADD(second, 1, [ExpiresAt]) WHERE [Container] = 'locked'";
            (await command.ExecuteNonQueryAsync()).ShouldBe(1);
            lease.StartTracking = true;

            var sweep = CreateProvider(services).SweepExpiredAsync(new()
            {
                ExpiresOnOrBefore = cutoff,
                BatchSize = 1,
                MaxBatches = 1
            });
            var reachedLease = await Task.WhenAny(lease.LeaseStarted.Task, Task.Delay(TimeSpan.FromSeconds(3))) == lease.LeaseStarted.Task;
            await transaction.RollbackAsync();
            Value(await sweep).DeletedKeys.ShouldBe([key]);
            reachedLease.ShouldBeTrue("Discovery waited for a writer's row lock before the lease command was issued.");
            lease.DiscoveryIsolation.ShouldBe(System.Data.IsolationLevel.ReadUncommitted);

            var request = new BlobRetentionSweepRequest { ExpiresOnOrBefore = cutoff, BatchSize = 1, MaxBatches = 1 };
            var deferred = new BlobKey("locked", "later");
            var client = CreateClient(services);
            await UploadAsync(client, deferred, [1], expiresAt: cutoff.AddMinutes(-1));
            lease.BeforeAcquire = async () =>
            {
                await using var writer = new SqlConnection(connectionString);
                await writer.OpenAsync();
                await using var update = writer.CreateCommand();
                update.CommandText = "UPDATE [__Storage_Blobs] SET [ExpiresAt] = DATEADD(hour, 1, [ExpiresAt]) WHERE [Name] = 'later'";
                (await update.ExecuteNonQueryAsync()).ShouldBe(1);
            };
            var changed = Value(await CreateProvider(services).SweepExpiredAsync(request));
            changed.SkippedCount.ShouldBe(1);
            changed.DeletedKeys.ShouldBeEmpty();
            Value(await client.ExistsAsync(deferred)).ShouldBeTrue();

            using var ambient = new TransactionScope(TransactionScopeOption.Required,
                new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);
            Value(await CreateProvider(services).SweepExpiredAsync(request)).DeletedKeys.ShouldBeEmpty();
            lease.DiscoveryIsolation.ShouldBeNull();
            Transaction.Current!.TransactionInformation.Status.ShouldBe(TransactionStatus.Active);
            ambient.Complete();
        }, interceptors: [lease]);
    }

    private static async Task<string> SetReadCommittedSnapshotAsync(string connectionString, bool enabled)
    {
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using var configuration = connection.CreateCommand();
        var setting = enabled ? "ON" : "OFF";
        configuration.CommandText = $"ALTER DATABASE [storage_reliability] SET READ_COMMITTED_SNAPSHOT {setting} WITH ROLLBACK IMMEDIATE";
        await configuration.ExecuteNonQueryAsync();
        configuration.CommandText = "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = N'storage_reliability'";
        (await configuration.ExecuteScalarAsync()).ShouldBe(enabled);
        return connection.ServerVersion;
    }

    private sealed class SweepRollbackProbe : DbTransactionInterceptor
    {
        /// <summary>Gets or sets an action to run after the next rollback.</summary>
        /// <example><code>probe.AfterRollback = RescheduleCandidateAsync;</code></example>
        public Func<CancellationToken, Task> AfterRollback { get; set; }

        /// <summary>Runs the action once the failed mutation releases its locks.</summary>
        /// <example><code>options.AddInterceptors(probe);</code></example>
        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            var action = this.AfterRollback;
            this.AfterRollback = null;
            return action?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }
    }

    private sealed class LeaseCommandProbe : DbCommandInterceptor
    {
        /// <summary>Enables command observation after test setup.</summary>
        /// <example><code>probe.StartTracking = true;</code></example>
        public bool StartTracking { get; set; }

        /// <summary>Signals that the candidate read completed and the lease command is about to run.</summary>
        /// <example><code>await probe.LeaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));</code></example>
        public TaskCompletionSource LeaseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets the local transaction isolation used by the latest candidate read.</summary>
        /// <example><code>probe.DiscoveryIsolation.ShouldBe(System.Data.IsolationLevel.ReadUncommitted);</code></example>
        public System.Data.IsolationLevel? DiscoveryIsolation { get; private set; }

        /// <summary>Gets or sets the action to run before the next lease command.</summary>
        /// <example><code>probe.BeforeAcquire = ExtendExpiryAsync;</code></example>
        public Func<Task> BeforeAcquire { get; set; }

        /// <summary>Records the isolation level of the discovery query.</summary>
        /// <example><code>options.AddInterceptors(probe);</code></example>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (this.StartTracking && command.CommandText.Contains("__Storage_Blobs", StringComparison.Ordinal) &&
                command.CommandText.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("ExpiresAt", StringComparison.Ordinal))
            {
                this.DiscoveryIsolation = command.Transaction?.IsolationLevel;
            }

            return ValueTask.FromResult(result);
        }

        /// <summary>Signals lease acquisition and runs an optional one-time concurrent change.</summary>
        /// <example><code>options.AddInterceptors(probe);</code></example>
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (this.StartTracking && command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("LeaseAcquiredUntil", StringComparison.Ordinal))
            {
                this.LeaseStarted.TrySetResult();
                if (this.BeforeAcquire is { } beforeAcquire)
                {
                    this.BeforeAcquire = null;
                    await beforeAcquire();
                }
            }

            return result;
        }
    }
}
