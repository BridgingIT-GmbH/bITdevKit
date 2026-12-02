namespace BridgingIT.DevKit.Infrastructure.Notifications;

using System.Buffers.Binary;
using System.Linq.Expressions;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Implements atomic notification mutations using relational conditional writes.</summary>
/// <example><code>notifications.WithEntityFrameworkOutbox&lt;ReservationsContext&gt;();</code></example>
public sealed class EntityFrameworkNotificationOutboxStore<TContext>(IServiceScopeFactory scopes) : INotificationOutboxStore
    where TContext : DbContext, INotificationOutboxContext
{
    private static readonly Expression<Func<NotificationOutboxEntity, NotificationOutboxRecord>> Metadata = row => new()
    {
        Id = row.Id,
        CorrelationId = row.CorrelationId,
        TypeKey = row.TypeKey,
        DeliveryKey = row.DeliveryKey,
        PayloadVersion = row.PayloadVersion,
        Fingerprint = row.Fingerprint,
        Revision = row.Revision,
        State = (NotificationDeliveryState)row.State,
        QueuedAt = DateTimeOffset.FromUnixTimeMilliseconds(row.QueuedAtEpochMilliseconds),
        NextAttemptAt = DateTimeOffset.FromUnixTimeMilliseconds(row.NextAttemptAtEpochMilliseconds),
        ExpiresAt = Offset(row.ExpiresAtEpochMilliseconds),
        LeaseToken = row.LeaseToken,
        LeaseExpiresAt = Offset(row.LeaseExpiresAtEpochMilliseconds),
        AttemptStartedAt = Offset(row.AttemptStartedAtEpochMilliseconds),
        AttemptCount = row.AttemptCount,
        AttemptsInCycle = row.AttemptsInCycle,
        CompletedAt = Offset(row.CompletedAtEpochMilliseconds),
        ArchivedAt = Offset(row.ArchivedAtEpochMilliseconds),
        AuditHandoff = row.AuditHandoff,
        AttemptScope = row.AttemptScope,
        RequiredRetryScope = row.RequiredRetryScope,
        AcceptedAt = Offset(row.AcceptedAtEpochMilliseconds),
        LastDisposition = (NotificationTransportDisposition?)row.LastDisposition,
        FailureCategory = row.FailureCategory,
        InternetMessageId = row.InternetMessageId,
        AcceptedRecipients = row.AcceptedRecipients,
        RejectedRecipients = row.RejectedRecipients,
        Resolution = (NotificationResolution?)row.Resolution,
        ResolvedState = (NotificationDeliveryState?)row.ResolvedState,
        Summary = row.Summary
    };

    /// <summary>Waits for the named context to finish database initialization.</summary>
    /// <example><code>await store.WaitUntilReadyAsync(cancellationToken);</code></example>
    public async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IDatabaseReadyService>() is { } readiness)
            await readiness.WaitForReadyAsync(typeof(TContext).Name, cancellationToken: cancellationToken);
    }

    private static TContext GetReadyContext(IServiceProvider services)
    {
        if (services.GetService<IDatabaseReadyService>() is { } readiness && !readiness.IsReady(typeof(TContext).Name))
            throw new InvalidOperationException("The notification outbox database is not ready.");

        return services.GetRequiredService<TContext>();
    }

    /// <inheritdoc />
    public async Task<Result<NotificationReceipt>> AdmitAsync(NotificationOutboxRecord record, NotificationPayload payload, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        record.QueuedAt = await DatabaseTimeAsync(context, cancellationToken);
        record.NextAttemptAt = record.NextAttemptAt > record.QueuedAt ? record.NextAttemptAt : record.QueuedAt;

        var row = new NotificationOutboxEntity
        {
            Id = record.Id,
            CorrelationId = record.CorrelationId,
            TypeKey = record.TypeKey,
            DeliveryKey = record.DeliveryKey,
            PayloadVersion = record.PayloadVersion,
            Fingerprint = record.Fingerprint,
            Revision = record.Revision,
            State = (int)record.State,
            QueuedAt = record.QueuedAt,
            NextAttemptAt = record.NextAttemptAt,
            ExpiresAt = record.ExpiresAt,
            LeaseToken = record.LeaseToken,
            LeaseExpiresAt = record.LeaseExpiresAt,
            AttemptStartedAt = record.AttemptStartedAt,
            AttemptCount = record.AttemptCount,
            AttemptsInCycle = record.AttemptsInCycle,
            CompletedAt = record.CompletedAt,
            ArchivedAt = record.ArchivedAt,
            AuditHandoff = record.AuditHandoff,
            AttemptScope = record.AttemptScope,
            RequiredRetryScope = record.RequiredRetryScope,
            AcceptedAt = record.AcceptedAt,
            LastDisposition = (int?)record.LastDisposition,
            FailureCategory = record.FailureCategory,
            InternetMessageId = record.InternetMessageId,
            AcceptedRecipients = record.AcceptedRecipients,
            RejectedRecipients = record.RejectedRecipients,
            Resolution = (int?)record.Resolution,
            ResolvedState = (int?)record.ResolvedState,
            Summary = record.Summary,
            Content = new()
            {
                Payload = payload.Data,
                BinaryParts = PackParts(payload.Parts)
            }
        };
        context.NotificationOutbox.Add(row);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return Result<NotificationReceipt>.Success(new(row.Id, row.QueuedAt));
        }
        catch (DbUpdateException)
        {
            var existing = await this.FindAsync(record.Id, cancellationToken);
            if (existing is null) throw;
            return NotificationOutboxOperations.Duplicate(existing, record.TypeKey, record.Fingerprint, record);
        }
    }

    /// <inheritdoc />
    public async Task<NotificationOutboxRecord> FindAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        return await context.NotificationOutbox.Where(row => row.Id == id).Select(Metadata)
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<NotificationPayload> LoadPayloadAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        var content = await context.NotificationOutbox.Where(row => row.Id == id)
            .Select(row => new { row.Content.Payload, row.Content.BinaryParts }).SingleOrDefaultAsync(cancellationToken);
        return content is null ? null : new(content.Payload, UnpackParts(content.BinaryParts));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NotificationOutboxRecord>> SelectDueAsync(IReadOnlyCollection<string> supported, int limit, CancellationToken cancellationToken)
    {
        if (supported.Count == 0) return [];
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        var now = (await DatabaseTimeAsync(context, cancellationToken)).ToUnixTimeMilliseconds();
        return await context.NotificationOutbox.AsNoTracking()
            .Where(row => row.ArchivedAtEpochMilliseconds == null && row.State == (int)NotificationDeliveryState.Pending &&
                row.NextAttemptAtEpochMilliseconds <= now && (row.ExpiresAtEpochMilliseconds == null || row.ExpiresAtEpochMilliseconds > now) && supported.Contains(row.DeliveryKey))
            .OrderBy(row => row.QueuedAtEpochMilliseconds).ThenBy(row => row.Id).Take(limit).Select(Metadata).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NotificationOutboxRecord>> SearchAsync(NotificationOutboxQuery query, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        var rows = Filter(context.NotificationOutbox.AsNoTracking(), query);
        if (query.Before is { } before && query.BeforeId is { } id)
        {
            var beforeMilliseconds = before.ToUnixTimeMilliseconds();
            rows = rows.Where(row => row.QueuedAtEpochMilliseconds < beforeMilliseconds ||
                row.QueuedAtEpochMilliseconds == beforeMilliseconds &&
                (row.Id.CompareTo(id) < 0 || query.IncludeBefore && row.Id == id));
        }

        return await rows.OrderByDescending(row => row.QueuedAtEpochMilliseconds).ThenByDescending(row => row.Id)
            .Take(Math.Clamp(query.Limit, 1, 200)).Select(Metadata).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<long> CountAsync(NotificationOutboxQuery query, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        return await Filter(context.NotificationOutbox.AsNoTracking(), query).LongCountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> TryWriteAsync(NotificationOutboxRecord row, Guid revision, Guid? requiredLeaseToken, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        var next = Guid.NewGuid();
        var matching = context.NotificationOutbox.Where(item => item.Id == row.Id && item.Revision == revision);
        var now = context.Database.SqlQueryRaw<long>(ClockSql(context));
        if (requiredLeaseToken.HasValue)
        {
            matching = matching.Where(item => item.LeaseToken == requiredLeaseToken && item.LeaseExpiresAtEpochMilliseconds > now.Single());
            if (row.State == NotificationDeliveryState.Leased && row.AttemptStartedAt.HasValue)
            {
                matching = matching.Where(item => item.AttemptStartedAtEpochMilliseconds != null || item.ExpiresAtEpochMilliseconds == null || item.ExpiresAtEpochMilliseconds > now.Single());
            }
        }
        else if (row.State == NotificationDeliveryState.Leased)
        {
            matching = matching.Where(item => item.State == (int)NotificationDeliveryState.Pending && item.ArchivedAtEpochMilliseconds == null &&
                item.NextAttemptAtEpochMilliseconds <= now.Single() && (item.ExpiresAtEpochMilliseconds == null || item.ExpiresAtEpochMilliseconds > now.Single()));
        }
        else
        {
            matching = matching.Where(item => item.LeaseExpiresAtEpochMilliseconds == null || item.LeaseExpiresAtEpochMilliseconds <= now.Single());
        }

        var count = await matching.ExecuteUpdateAsync(update => update
            .SetProperty(item => item.Revision, next)
            .SetProperty(item => item.State, (int)row.State)
            .SetProperty(item => item.NextAttemptAtEpochMilliseconds, row.NextAttemptAt.ToUnixTimeMilliseconds())
            .SetProperty(item => item.LeaseToken, row.LeaseToken)
            .SetProperty(item => item.LeaseExpiresAtEpochMilliseconds, row.LeaseExpiresAt?.ToUnixTimeMilliseconds())
            .SetProperty(item => item.AttemptStartedAtEpochMilliseconds, row.AttemptStartedAt?.ToUnixTimeMilliseconds())
            .SetProperty(item => item.AttemptScope, row.AttemptScope)
            .SetProperty(item => item.RequiredRetryScope, row.RequiredRetryScope)
            .SetProperty(item => item.AcceptedAtEpochMilliseconds, row.AcceptedAt?.ToUnixTimeMilliseconds())
            .SetProperty(item => item.LastDisposition, (int?)row.LastDisposition)
            .SetProperty(item => item.AttemptCount, row.AttemptCount)
            .SetProperty(item => item.AttemptsInCycle, row.AttemptsInCycle)
            .SetProperty(item => item.CompletedAtEpochMilliseconds, row.CompletedAt?.ToUnixTimeMilliseconds())
            .SetProperty(item => item.ArchivedAtEpochMilliseconds, row.ArchivedAt?.ToUnixTimeMilliseconds())
            .SetProperty(item => item.FailureCategory, row.FailureCategory)
            .SetProperty(item => item.AcceptedRecipients, row.AcceptedRecipients)
            .SetProperty(item => item.RejectedRecipients, row.RejectedRecipients)
            .SetProperty(item => item.Resolution, (int?)row.Resolution)
            .SetProperty(item => item.ResolvedState, (int?)row.ResolvedState), cancellationToken);
        if (count != 1) return false;
        row.Revision = next;
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NotificationOutboxRecord>> SelectMaintenanceAsync(
        NotificationMaintenanceKind kind, DateTimeOffset cutoff, int limit, CancellationToken cancellationToken,
        IReadOnlyCollection<string> supported = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        var rows = context.NotificationOutbox.AsNoTracking();
        if (supported is { Count: 0 }) return [];
        if (supported is not null) rows = rows.Where(row => supported.Contains(row.DeliveryKey));
        var cutoffMilliseconds = cutoff.ToUnixTimeMilliseconds();
        var candidates = kind switch
        {
            NotificationMaintenanceKind.Recover => rows.Where(row => row.ArchivedAtEpochMilliseconds == null &&
                row.State == (int)NotificationDeliveryState.Leased && row.LeaseExpiresAtEpochMilliseconds <= cutoffMilliseconds).OrderBy(row => row.LeaseExpiresAtEpochMilliseconds),
            NotificationMaintenanceKind.Expire => rows.Where(row => row.ArchivedAtEpochMilliseconds == null &&
                row.State == (int)NotificationDeliveryState.Pending && row.ExpiresAtEpochMilliseconds <= cutoffMilliseconds).OrderBy(row => row.ExpiresAtEpochMilliseconds),
            NotificationMaintenanceKind.Archive => rows.Where(row => row.ArchivedAtEpochMilliseconds == null && row.CompletedAtEpochMilliseconds <= cutoffMilliseconds &&
                (row.State == (int)NotificationDeliveryState.Accepted || row.State == (int)NotificationDeliveryState.Canceled ||
                 row.State == (int)NotificationDeliveryState.Expired ||
                 row.State == (int)NotificationDeliveryState.Resolved)).OrderBy(row => row.CompletedAtEpochMilliseconds),
            NotificationMaintenanceKind.Purge => rows.Where(row => row.ArchivedAtEpochMilliseconds <= cutoffMilliseconds).OrderBy(row => row.ArchivedAtEpochMilliseconds),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        return await candidates.ThenBy(row => row.Id).Take(limit).Select(Metadata).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> PurgeAsync(Guid id, Guid revision, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = GetReadyContext(scope.ServiceProvider);
        return await context.NotificationOutbox.Where(row => row.Id == id && row.ArchivedAtEpochMilliseconds != null && row.Revision == revision)
            .ExecuteDeleteAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await DatabaseTimeAsync(GetReadyContext(scope.ServiceProvider), cancellationToken);
    }

    private static byte[] PackParts(IReadOnlyList<byte[]> parts)
    {
        if (parts.Count == 0) return [];
        var buffer = new byte[parts.Sum(part => checked(sizeof(int) + part.Length))];
        var remaining = buffer.AsSpan();
        foreach (var part in parts)
        {
            BinaryPrimitives.WriteInt32LittleEndian(remaining, part.Length);
            part.CopyTo(remaining[sizeof(int)..]);
            remaining = remaining[(sizeof(int) + part.Length)..];
        }

        return buffer;
    }

    private static IReadOnlyList<byte[]> UnpackParts(ReadOnlySpan<byte> remaining)
    {
        if (remaining.IsEmpty) return [];
        var parts = new List<byte[]>();
        while (!remaining.IsEmpty)
        {
            if (remaining.Length < sizeof(int)) throw new InvalidDataException("A notification binary part is missing its length.");
            var length = BinaryPrimitives.ReadInt32LittleEndian(remaining);
            remaining = remaining[sizeof(int)..];
            if (length < 0 || length > remaining.Length) throw new InvalidDataException("A notification binary part has an invalid length.");
            parts.Add(remaining[..length].ToArray());
            remaining = remaining[length..];
        }

        return parts;
    }

    private static IQueryable<NotificationOutboxEntity> Filter(IQueryable<NotificationOutboxEntity> rows, NotificationOutboxQuery query)
    {
        if (query.TypeKey is { Length: > 0 } key) rows = rows.Where(row => row.TypeKey == key);
        if (query.State.HasValue) rows = rows.Where(row => row.State == (int)query.State.Value);
        if (query.Archived.HasValue) rows = rows.Where(row => (row.ArchivedAtEpochMilliseconds != null) == query.Archived.Value);
        if (query.From.HasValue) rows = rows.Where(row => row.QueuedAtEpochMilliseconds >= query.From.Value.ToUnixTimeMilliseconds());
        if (query.Until.HasValue) rows = rows.Where(row => row.QueuedAtEpochMilliseconds < query.Until.Value.ToUnixTimeMilliseconds());
        if (query.Summary is { Length: > 0 } summary) rows = rows.Where(row => row.Summary.Contains(summary));
        return rows;
    }

    private static DateTimeOffset? Offset(long? epochMilliseconds) =>
        epochMilliseconds.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(epochMilliseconds.Value) : null;

    private static async Task<DateTimeOffset> DatabaseTimeAsync(TContext context, CancellationToken cancellationToken) =>
        DateTimeOffset.FromUnixTimeMilliseconds(await context.Database.SqlQueryRaw<long>(ClockSql(context)).SingleAsync(cancellationToken));

    private static string ClockSql(TContext context) => context.Database.ProviderName switch
    {
        "Microsoft.EntityFrameworkCore.SqlServer" => "SELECT DATEDIFF_BIG(MILLISECOND, '19700101', SYSUTCDATETIME()) AS Value",
        "Npgsql.EntityFrameworkCore.PostgreSQL" => "SELECT CAST(EXTRACT(EPOCH FROM clock_timestamp()) * 1000 AS bigint) AS \"Value\"",
        "Microsoft.EntityFrameworkCore.Sqlite" => "SELECT CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER) AS Value",
        _ => throw new NotSupportedException("The notification outbox requires SQL Server, PostgreSQL, or SQLite.")
    };
}
