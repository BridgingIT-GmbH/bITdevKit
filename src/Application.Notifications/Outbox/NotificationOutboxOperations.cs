namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Applies notification transitions through the store's conditional writes.</summary>
/// <example><code>await operations.CancelAsync(id, "email", cancellationToken);</code></example>
public sealed class NotificationOutboxOperations(INotificationOutboxStore store)
{
    private const string RetryCanceledAfterUnknown = "retry-canceled-after-unknown";

    /// <summary>Checks a repeated submission and records whether it matches the original or conflicts with it.</summary>
    /// <example><code>var result = NotificationOutboxOperations.Duplicate(row, "email", hash, submission);</code></example>
    public static Result<NotificationReceipt> Duplicate(NotificationOutboxRecord row, string key, string fingerprint,
        NotificationOutboxRecord submission = null)
    {
        if (row.TypeKey != key || row.Fingerprint != fingerprint)
        {
            submission?.MarkConflictingAdmission();
            return Result<NotificationReceipt>.Failure(new ConflictError("The notification ID already identifies a different submission."));
        }

        submission?.MarkReplay();
        return Result<NotificationReceipt>.Success(new(row.Id, row.QueuedAt));
    }

    /// <summary>Stops pending delivery of the specified type and preserves an unknown outcome that triggered an automatic retry.</summary>
    /// <example><code>await operations.CancelAsync(id, "email", cancellationToken);</code></example>
    public Task<Result> CancelAsync(Guid id, string typeKey, CancellationToken cancellationToken) =>
        this.MutateAsync(id, (row, now) =>
        {
            if (row.State != NotificationDeliveryState.Pending) return false;

            if (row.RequiredRetryScope is not null)
            {
                row.RequiredRetryScope = null;
                row.FailureCategory = RetryCanceledAfterUnknown;
                Finish(row, NotificationDeliveryState.Unknown, now);
            }
            else
            {
                Finish(row, NotificationDeliveryState.Canceled, now);
            }

            return true;
        }, cancellationToken, typeKey, row => row.State == NotificationDeliveryState.Canceled ||
            (row.State == NotificationDeliveryState.Unknown && row.FailureCategory == RetryCanceledAfterUnknown));

    /// <summary>Schedules an explicit resend of a failure or unknown outcome.</summary>
    /// <example><code>await operations.RetryAsync(id, cancellationToken);</code></example>
    public Task<Result> RetryAsync(Guid id, CancellationToken cancellationToken) =>
        this.MutateAsync(id, (row, now) =>
        {
            if (row.ArchivedAt.HasValue || row.ExpiresAt <= now ||
                row.State is not (NotificationDeliveryState.Failed or NotificationDeliveryState.Unknown)) return false;
            row.State = NotificationDeliveryState.Pending;
            row.AttemptsInCycle = 0;
            row.RequiredRetryScope = null;
            row.NextAttemptAt = now;
            row.CompletedAt = null;
            return true;
        }, cancellationToken);

    /// <summary>Closes an unresolved item without resending it.</summary>
    /// <example><code>await operations.ResolveAsync(id, NotificationResolution.ClosedWithoutResend, cancellationToken);</code></example>
    public Task<Result> ResolveAsync(Guid id, NotificationResolution resolution, CancellationToken cancellationToken) =>
        this.MutateAsync(id, (row, now) =>
        {
            if (!Enum.IsDefined(resolution) || row.State is not
                (NotificationDeliveryState.Failed or NotificationDeliveryState.Unknown or NotificationDeliveryState.PartiallyAccepted)) return false;
            row.ResolvedState = row.State;
            row.Resolution = resolution;
            Finish(row, NotificationDeliveryState.Resolved, now);
            return true;
        }, cancellationToken);

    /// <summary>Marks an eligible completed notification as archived.</summary>
    /// <example><code>await operations.ArchiveAsync(id, cancellationToken);</code></example>
    public Task<Result> ArchiveAsync(Guid id, CancellationToken cancellationToken) =>
        this.MutateAsync(id, (row, now) =>
        {
            if (!IsComplete(row.State)) return false;
            row.ArchivedAt ??= now;
            return true;
        }, cancellationToken);

    /// <summary>Deletes an archived notification and its payload if it is still archived.</summary>
    /// <example><code>await operations.PurgeAsync(id, cancellationToken);</code></example>
    public async Task<Result> PurgeAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            var row = await store.FindAsync(id, cancellationToken);
            if (row is null) return Result.Failure(new NotFoundError());
            return row.ArchivedAt.HasValue && await store.PurgeAsync(id, row.Revision, cancellationToken)
                ? Result.Success()
                : Conflict();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure(new NotificationError("The notification could not be purged."));
        }
    }

    /// <summary>Determines whether an outcome is eligible for archiving.</summary>
    /// <example><code>var canArchive = NotificationOutboxOperations.IsComplete(state);</code></example>
    public static bool IsComplete(NotificationDeliveryState state) => state is
        NotificationDeliveryState.Accepted or NotificationDeliveryState.Canceled or NotificationDeliveryState.Expired or NotificationDeliveryState.Resolved;

    /// <summary>Clears the active lease and records the terminal timestamp.</summary>
    /// <example><code>NotificationOutboxOperations.Finish(row, NotificationDeliveryState.Accepted, now);</code></example>
    public static void Finish(NotificationOutboxRecord row, NotificationDeliveryState state, DateTimeOffset now)
    {
        row.State = state;
        row.CompletedAt = now;
        Release(row);
    }

    /// <summary>Clears the claim so a subsequent attempt can acquire a new token.</summary>
    /// <example><code>NotificationOutboxOperations.Release(row);</code></example>
    public static void Release(NotificationOutboxRecord row)
    {
        row.LeaseToken = null;
        row.LeaseExpiresAt = null;
        row.AttemptStartedAt = null;
    }

    private async Task<Result> MutateAsync(Guid id, Func<NotificationOutboxRecord, DateTimeOffset, bool> mutate,
        CancellationToken cancellationToken, string typeKey = null, Func<NotificationOutboxRecord, bool> alreadyApplied = null)
    {
        try
        {
            var row = await store.FindAsync(id, cancellationToken);
            if (row is null || (typeKey is not null && row.TypeKey != typeKey)) return Result.Failure(new NotFoundError());
            if (alreadyApplied?.Invoke(row) == true) return Result.Success();
            var revision = row.Revision;
            var now = await store.UtcNowAsync(cancellationToken);
            if (row.State == NotificationDeliveryState.Leased || !mutate(row, now)) return Conflict();
            if (await store.TryWriteAsync(row, revision, null, cancellationToken)) return Result.Success();
            var current = await store.FindAsync(id, cancellationToken);
            if (current is null || (typeKey is not null && current.TypeKey != typeKey)) return Result.Failure(new NotFoundError());
            return alreadyApplied?.Invoke(current) == true ? Result.Success() : Conflict();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure(new NotificationError("The notification state could not be changed."));
        }
    }

    private static Result Conflict() => Result.Failure(new ConflictError("The notification cannot be changed in its current state."));
}
