namespace BridgingIT.DevKit.Application.Notifications;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Processes the shared outbox on its interval or after durable admission.</summary>
/// <example><code>services.AddBackgroundWorker&lt;NotificationOutboxService, INotificationOutboxWakeup&gt;();</code></example>
public sealed class NotificationOutboxService(
    NotificationOutboxPolicy policy, IHostApplicationLifetime lifetime, IServiceScopeFactory scopes,
    ILogger<NotificationOutboxService> logger, NotificationAudit audit, TimeProvider clock = null)
    : BackgroundWorkerService(CreateWorkerOptions(policy), lifetime, scopes, logger, clock),
        INotificationOutboxWakeup
{
    private static readonly JsonSerializerOptions JsonOptions = DefaultJsonSerializerOptions.Create();
    private static readonly BackgroundWorkOperation<ValueTuple, NotificationSweepResult> Sweep = new(
        "deliver-notifications", async (services, _, ct) =>
            await services.GetRequiredService<NotificationOutboxService>().SweepAsync(services, ct),
        result => result.Sent > 0 && result.Failed > 0);
    private readonly ConcurrentDictionary<string, byte> unfinishedAttempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> unfinishedKeyLookups = new(StringComparer.Ordinal);
    private volatile bool startupCompleted;
    private readonly IServiceScopeFactory scopes = scopes;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "deliver-notifications";

    /// <inheritdoc />
    protected override Task ExecuteIterationAsync(CancellationToken cancellationToken) =>
        this.ExecuteAutomaticAsync(Sweep, default, cancellationToken);

    /// <inheritdoc />
    public void Wake()
    {
        if (policy.Immediate && this.startupCompleted)
        {
            _ = this.Enqueue(Sweep, default);
        }
    }

    private static BackgroundWorkerServiceOptions CreateWorkerOptions(NotificationOutboxPolicy policy)
    {
        var options = policy.Immediate
            ? BackgroundWorkerServiceOptions.Combined(policy.Interval, policy.WakeCapacity)
            : BackgroundWorkerServiceOptions.Periodic(policy.Interval);
        options.StartupDelay = policy.StartupDelay;
        return options;
    }

    private async Task<Result<NotificationSweepResult>> SweepAsync(IServiceProvider services, CancellationToken ct)
    {
        var store = services.GetRequiredService<INotificationOutboxStore>();
        var registry = services.GetRequiredService<NotificationTypeRegistry>();
        try
        {
            if (!this.startupCompleted)
            {
                await store.WaitUntilReadyAsync(ct);
                if (policy.StartupRetention)
                    await this.RunRetentionAsync(store, ct);
                this.startupCompleted = true;
            }

            await this.RecoverAsync(store, registry, services, ct);
            await this.RunRetentionAsync(store, ct);
            var available = registry.Supported.Where(key => !this.unfinishedAttempts.ContainsKey(key)).ToArray();
            var due = await store.SelectDueAsync(available, policy.BatchSize, ct);
            var sent = 0;
            var failed = 0;
            foreach (var row in due)
            {
                ct.ThrowIfCancellationRequested();
                if (this.unfinishedAttempts.ContainsKey(row.DeliveryKey)) continue;
                var result = await this.DeliverAsync(store, registry, row, ct);
                if (result == NotificationTransportDisposition.Accepted) sent++;
                else if (result.HasValue) failed++;
            }

            var counts = new NotificationSweepResult(sent, failed);
            return sent == 0 && failed > 0
                ? Result<NotificationSweepResult>.Failure(counts).WithError(new NotificationError("No attempted notifications were accepted."))
                : Result<NotificationSweepResult>.Success(counts);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError("Notification outbox sweep failed ({ErrorType})", exception.GetType().Name);
            return Result<NotificationSweepResult>.Failure(new NotificationError("The outbox sweep could not complete."));
        }
    }

    private async Task RecoverAsync(
        INotificationOutboxStore store, NotificationTypeRegistry registry, IServiceProvider services, CancellationToken ct)
    {
        var now = await store.UtcNowAsync(ct);
        var expiredLeases = await store.SelectMaintenanceAsync(NotificationMaintenanceKind.Recover, now, policy.BatchSize, ct, registry.Supported);
        foreach (var row in expiredLeases)
        {
            var attemptStarted = row.AttemptStartedAt.HasValue;
            if (attemptStarted)
            {
                row.FailureCategory = "lease-expired-after-start";
                row.LastDisposition = NotificationTransportDisposition.Unknown;
                var scope = ResolveScope(registry.Get(row.TypeKey, row.PayloadVersion), services);
                this.FinishUnknown(row, scope, now);
            }
            else if (row.ExpiresAt <= now)
            {
                FinishExpired(row, now);
            }
            else
            {
                row.State = NotificationDeliveryState.Pending;
                NotificationOutboxOperations.Release(row);
            }

            if (await store.TryWriteAsync(row, row.Revision, null, ct) && attemptStarted)
            {
                await audit.RecordRecoveredDeliveryAsync(row);
            }
        }

        foreach (var row in await store.SelectMaintenanceAsync(NotificationMaintenanceKind.Expire, now, policy.BatchSize, ct))
        {
            FinishExpired(row, now);
            await store.TryWriteAsync(row, row.Revision, null, ct);
        }
    }

    private async Task RunRetentionAsync(INotificationOutboxStore store, CancellationToken ct)
    {
        var now = await store.UtcNowAsync(ct);
        if (policy.ArchiveAfter is { } archive && archive <= now - DateTimeOffset.MinValue)
        {
            foreach (var row in await store.SelectMaintenanceAsync(NotificationMaintenanceKind.Archive, now - archive, policy.BatchSize, ct))
            {
                row.ArchivedAt = now;
                await store.TryWriteAsync(row, row.Revision, null, ct);
            }
        }

        if (policy.PurgeAfter is { } purge && purge <= now - DateTimeOffset.MinValue)
        {
            foreach (var row in await store.SelectMaintenanceAsync(NotificationMaintenanceKind.Purge, now - purge, policy.BatchSize, ct))
            {
                await store.PurgeAsync(row.Id, row.Revision, ct);
            }
        }
    }

    private async Task<NotificationTransportDisposition?> DeliverAsync(
        INotificationOutboxStore store, NotificationTypeRegistry registry, NotificationOutboxRecord row, CancellationToken ct)
    {
        var registration = registry.Get(row.TypeKey, row.PayloadVersion);
        if (registration is null) return null;

        using var correlation = CorrelationId.BeginScope(row.CorrelationId);
        using var logScope = logger.BeginScope(new Dictionary<string, object> { [CorrelationId.HeaderName] = row.CorrelationId });
        var now = await store.UtcNowAsync(ct);
        if (row.ExpiresAt <= now) return null;

        var token = Guid.NewGuid();
        row.State = NotificationDeliveryState.Leased;
        row.LeaseToken = token;
        row.LeaseExpiresAt = this.LeaseDeadline(now);
        if (!await store.TryWriteAsync(row, row.Revision, null, ct)) return null;

        NotificationDeliveryOutcome outcome;
        var scope = this.scopes.CreateAsyncScope();
        var scopeTransferred = false;
        var providerScope = ResolveScope(registration, scope.ServiceProvider);
        try
        {
            var stored = await store.LoadPayloadAsync(row.Id, ct);
            stored = await NotificationContentProtection.UnprotectAsync(row, stored,
                keyId => this.ResolveDeliveryKeyAsync(keyId, registration.AttemptTimeout ?? policy.AttemptTimeout, ct));
            var payload = stored is not null ? JsonSerializer.Deserialize(stored.Data, registration.MessageType, JsonOptions) : null;
            if (payload is null) throw new JsonException();
            registration.RestoreBinaryParts?.Invoke(payload, stored.Parts);

            now = await store.UtcNowAsync(ct);
            if (row.ExpiresAt <= now)
            {
                FinishExpired(row, now);
                await store.TryWriteAsync(row, row.Revision, token, ct);
                return null;
            }

            if (row.RequiredRetryScope is not null && row.RequiredRetryScope != providerScope)
            {
                row.RequiredRetryScope = null;
                row.FailureCategory = "deduplication-scope-changed";
                NotificationOutboxOperations.Finish(row, NotificationDeliveryState.Unknown, now);
                await store.TryWriteAsync(row, row.Revision, token, ct);
                return NotificationTransportDisposition.Unknown;
            }

            row.AttemptStartedAt = now;
            row.AttemptScope = providerScope;
            row.AttemptCount++;
            row.AttemptsInCycle++;
            row.LeaseExpiresAt = this.LeaseDeadline(now);
            if (!await store.TryWriteAsync(row, row.Revision, token, ct)) return null;

            var committed = await audit.DeliverAsync(row, async () =>
            {
                scopeTransferred = true;
                var attempted = await this.InvokeTransportAsync(store, registration, scope, row, payload, ct);
                return await this.CompleteAsync(store, row.Id, token, attempted, providerScope, ct);
            });
            return committed?.LastDisposition ?? NotificationTransportDisposition.Unknown;
        }
        catch (NotificationContentProtection.NotificationEncryptionKeyUnavailableException) when (!scopeTransferred)
        {
            now = await store.UtcNowAsync(ct);
            row.FailureCategory = "encryption-key-unavailable";
            var delay = TimeSpan.FromMilliseconds(Math.Min(TimeSpan.FromDays(365).TotalMilliseconds, policy.RetryDelay.TotalMilliseconds));
            var retryAt = now + delay;
            if (row.ExpiresAt <= now || (row.RequiredRetryScope is not null && row.ExpiresAt <= retryAt))
            {
                FinishExpired(row, now);
            }
            else
            {
                NotificationOutboxOperations.Release(row);
                row.State = NotificationDeliveryState.Pending;
                row.NextAttemptAt = retryAt;
            }

            await store.TryWriteAsync(row, row.Revision, token, ct);
            return NotificationTransportDisposition.Retryable;
        }
        catch (Exception exception) when (!scopeTransferred && NotificationContentProtection.IsProtected(row) &&
            (exception is CryptographicException or InvalidDataException))
        {
            now = await store.UtcNowAsync(ct);
            row.FailureCategory = "encrypted-content-invalid";
            var state = row.RequiredRetryScope is null ? NotificationDeliveryState.Failed : NotificationDeliveryState.Unknown;
            row.RequiredRetryScope = null;
            NotificationOutboxOperations.Finish(row, state, now);
            await store.TryWriteAsync(row, row.Revision, token, ct);
            return NotificationTransportDisposition.PermanentFailure;
        }
        catch (Exception exception) when (!scopeTransferred && (exception is JsonException or InvalidDataException))
        {
            outcome = new(NotificationTransportDisposition.PermanentFailure, "payload-invalid");
        }

        finally
        {
            if (!scopeTransferred) await scope.DisposeAsync();
        }

        if (await this.CompleteAsync(store, row.Id, token, outcome, providerScope, ct) is null)
            return NotificationTransportDisposition.Unknown;
        return outcome.Disposition;
    }

    private async Task<EncryptionKeyMaterial> ResolveDeliveryKeyAsync(
        string keyId, TimeSpan attemptTimeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.unfinishedKeyLookups.TryAdd(keyId, 0))
            throw new NotificationContentProtection.NotificationEncryptionKeyUnavailableException();

        // Leave time to release the claim and schedule a retry before the lease expires.
        var budget = TimeSpan.FromTicks(Math.Min(attemptTimeout.Ticks, policy.LeaseDuration.Ticks / 2));
        using var timeout = new CancellationTokenSource(budget, this.TimeProvider);
        using var lookupCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var lookupToken = lookupCancellation.Token;
        var lookup = Task.Run(async () =>
        {
            try
            {
                // A provider that ignores cancellation keeps its own scope until it finishes.
                await using var lookupScope = this.scopes.CreateAsyncScope();
                return await NotificationContentProtection.ResolveKeyAsync(lookupScope.ServiceProvider, keyId, lookupToken);
            }
            catch (Exception exception)
            {
                if (exception is not (OperationCanceledException or NotificationContentProtection.NotificationEncryptionKeyUnavailableException))
                    logger.LogWarning("Notification encryption key lookup failed ({ErrorType})", exception.GetType().Name);
                return null;
            }
            finally
            {
                this.unfinishedKeyLookups.TryRemove(keyId, out _);
            }
        }, CancellationToken.None);

        try
        {
            var key = await lookup.WaitAsync(lookupToken);
            cancellationToken.ThrowIfCancellationRequested();
            return key ?? throw new NotificationContentProtection.NotificationEncryptionKeyUnavailableException();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new NotificationContentProtection.NotificationEncryptionKeyUnavailableException();
        }
    }

    private async Task<NotificationDeliveryOutcome> InvokeTransportAsync(
        INotificationOutboxStore store, NotificationRegistration registration, AsyncServiceScope scope,
        NotificationOutboxRecord row, object payload, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(registration.AttemptTimeout ?? policy.AttemptTimeout, this.TimeProvider);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var finished = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
        var renewal = this.RenewAsync(store, row.Id, row.LeaseToken.Value, attempt, finished.Token);
        var token = attempt.Token;
        var send = Task.Run(() => this.SendInScopeAsync(registration, scope, row, payload, token), CancellationToken.None);
        try
        {
            return await send.WaitAsync(attempt.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            return new(NotificationTransportDisposition.Unknown, timeout.IsCancellationRequested ? "transport-timeout" : "lease-lost");
        }
        finally
        {
            if (!send.IsCompleted)
            {
                this.unfinishedAttempts.TryAdd(row.DeliveryKey, 0);
                _ = this.ObserveLateAttemptAsync(row.DeliveryKey, send);
            }

            await finished.CancelAsync();
            await renewal;
        }
    }

    private async Task<NotificationDeliveryOutcome> SendInScopeAsync(NotificationRegistration registration,
        AsyncServiceScope scope, NotificationOutboxRecord row, object payload, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await registration.Send(scope.ServiceProvider, payload,
                new(row.Id, row.AttemptCount, row.InternetMessageId), cancellationToken)
                ?? new(NotificationTransportDisposition.Unknown, "transport-outcome-missing");
        }
        catch (Exception exception)
        {
            logger.LogWarning("Transport outcome unknown for notification {NotificationId} ({ErrorType})", row.Id, exception.GetType().Name);
            return new(NotificationTransportDisposition.Unknown, "transport-outcome-unknown");
        }
        finally
        {
            try
            {
                await scope.DisposeAsync();
            }
            catch (Exception exception)
            {
                logger.LogWarning("Could not dispose the transport scope for notification {NotificationId} ({ErrorType})", row.Id, exception.GetType().Name);
            }
        }
    }

    private async Task ObserveLateAttemptAsync(string deliveryKey, Task<NotificationDeliveryOutcome> send)
    {
        try
        {
            await send;
        }
        finally
        {
            this.unfinishedAttempts.TryRemove(deliveryKey, out _);
        }
    }

    private async Task RenewAsync(INotificationOutboxStore store, Guid id, Guid token,
        CancellationTokenSource attempt, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromTicks(policy.LeaseDuration.Ticks / 3), this.TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var row = await store.FindAsync(id, ct);
                if (row?.LeaseToken != token) break;
                row.LeaseExpiresAt = this.LeaseDeadline(await store.UtcNowAsync(ct));
                if (!await store.TryWriteAsync(row, row.Revision, token, ct)) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Could not renew notification lease for {NotificationId} ({ErrorType})", id, exception.GetType().Name);
        }

        await attempt.CancelAsync();
    }

    private async Task<NotificationOutboxRecord> CompleteAsync(INotificationOutboxStore store, Guid id, Guid token,
        NotificationDeliveryOutcome outcome, string providerScope, CancellationToken ct)
    {
        var row = await store.FindAsync(id, ct);
        if (row?.LeaseToken != token) return null;
        var now = await store.UtcNowAsync(ct);
        row.LastDisposition = outcome.Disposition;
        row.AcceptedRecipients = outcome.AcceptedRecipients;
        row.RejectedRecipients = outcome.RejectedRecipients;
        row.FailureCategory = outcome.FailureCategory is { Length: > 0 and <= 120 } category &&
            category.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? category : null;

        var hasUnknownOutcome = row.RequiredRetryScope is not null;
        if (outcome.Disposition == NotificationTransportDisposition.Unknown ||
            (hasUnknownOutcome && outcome.Disposition == NotificationTransportDisposition.Retryable))
        {
            this.FinishUnknown(row, providerScope, now);
            return await store.TryWriteAsync(row, row.Revision, token, ct) ? row : null;
        }

        row.RequiredRetryScope = null;
        if (outcome.Disposition is NotificationTransportDisposition.Accepted or NotificationTransportDisposition.PartiallyAccepted)
        {
            row.AcceptedAt = now;
        }

        var state = outcome.Disposition switch
        {
            NotificationTransportDisposition.Accepted => NotificationDeliveryState.Accepted,
            NotificationTransportDisposition.PartiallyAccepted => NotificationDeliveryState.PartiallyAccepted,
            NotificationTransportDisposition.Retryable when row.AttemptsInCycle < policy.MaxAttempts =>
                row.ExpiresAt <= now ? NotificationDeliveryState.Expired : NotificationDeliveryState.Pending,
            _ => hasUnknownOutcome ? NotificationDeliveryState.Unknown : NotificationDeliveryState.Failed
        };

        this.FinishAttempt(row, state, now);
        return await store.TryWriteAsync(row, row.Revision, token, ct) ? row : null;
    }

    private static void FinishExpired(NotificationOutboxRecord row, DateTimeOffset now)
    {
        if (row.RequiredRetryScope is not null)
        {
            row.RequiredRetryScope = null;
            NotificationOutboxOperations.Finish(row, NotificationDeliveryState.Unknown, now);
            return;
        }

        NotificationOutboxOperations.Finish(row, NotificationDeliveryState.Expired, now);
    }

    private void FinishUnknown(NotificationOutboxRecord row, string providerScope, DateTimeOffset now)
    {
        var retryScope = row.RequiredRetryScope ?? row.AttemptScope;
        var canRetry = retryScope is not null && retryScope == providerScope &&
            row.AttemptsInCycle < policy.MaxAttempts && !(row.ExpiresAt <= now);
        row.RequiredRetryScope = canRetry ? retryScope : null;
        this.FinishAttempt(row, canRetry ? NotificationDeliveryState.Pending : NotificationDeliveryState.Unknown, now);
        if (canRetry && row.ExpiresAt <= row.NextAttemptAt)
        {
            row.RequiredRetryScope = null;
            NotificationOutboxOperations.Finish(row, NotificationDeliveryState.Unknown, now);
        }
    }

    private void FinishAttempt(NotificationOutboxRecord row, NotificationDeliveryState state, DateTimeOffset now)
    {
        NotificationOutboxOperations.Finish(row, state, now);
        if (state == NotificationDeliveryState.Pending)
        {
            row.CompletedAt = null;
            row.NextAttemptAt = now.AddMilliseconds(Math.Min(TimeSpan.FromDays(365).TotalMilliseconds,
                policy.RetryDelay.TotalMilliseconds * Math.Pow(2, row.AttemptsInCycle - 1)));
        }
    }

    private static string ResolveScope(NotificationRegistration registration, IServiceProvider services)
    {
        try
        {
            var value = registration?.DeduplicationScope?.Invoke(services);
            return string.IsNullOrWhiteSpace(value) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private DateTimeOffset LeaseDeadline(DateTimeOffset now) => now + policy.LeaseDuration;
}

/// <summary>Reports the number of delivery outcomes from one sweep.</summary>
/// <example><code>var result = new NotificationSweepResult(3, 1);</code></example>
/// <param name="Sent">The number of confirmed acceptances.</param>
/// <param name="Failed">The number of other attempted outcomes.</param>
public sealed record NotificationSweepResult(int Sent, int Failed);
