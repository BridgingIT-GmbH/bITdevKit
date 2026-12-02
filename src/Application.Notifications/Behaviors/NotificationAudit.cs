namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Selects which notification boundaries use DevKit Auditing.</summary>
/// <example><code>var selection = new NotificationAuditSelection(Admission: true, Delivery: false);</code></example>
/// <param name="Admission">Whether to record durable admission.</param>
/// <param name="Delivery">Whether to record transport attempts and their lease recovery.</param>
public sealed record NotificationAuditSelection(bool Admission = false, bool Delivery = false);

/// <summary>Captures safe admission and delivery outcomes through DevKit Auditing when registered.</summary>
/// <example><code>await audit.AdmitAsync(row, () => store.AdmitAsync(row, payload, cancellationToken));</code></example>
public sealed class NotificationAudit(IServiceScopeFactory scopes, NotificationAuditSelection selection)
{
    /// <summary>Captures the notification submission and its admission outcome.</summary>
    /// <example><code>await audit.AdmitAsync(row, commit);</code></example>
    public Task<Result<NotificationReceipt>> AdmitAsync(NotificationOutboxRecord row, Func<Task<Result<NotificationReceipt>>> commit)
    {
        if (!selection.Admission) return commit();
        var handoff = new Dictionary<string, object>();
        return AuditSourceExecutor.RunProducerAsync(scopes, "Notifications", row.Id.ToString("D"), handoff,
            options => options.Key("notifications.admit").Kind("NotificationAdmission"), () =>
            {
                row.AuditHandoff = AuditHandoffMetadata.Read(handoff);
                return commit();
            },
            new() { Feature = "Notifications", RequestId = row.Id.ToString("D") },
            completed: (scope, result) =>
            {
                if (row.TypeKey is not null) scope.SetDetail("notification.type", AuditValue.From(row.TypeKey));
                var reason = row.GetAdmissionRejectionReason();
                var outcome = result.IsSuccess ? row.IsReplay() ? "Duplicate" : "Queued" : reason is null ? "Failed" : "Rejected";
                scope.SetDetail("notification.outcome", AuditValue.From(outcome));
                if (reason is not null) scope.SetDetail("notification.reason", AuditValue.From(reason));
                scope.Complete(result.IsSuccess ? AuditOutcome.Succeeded : reason is null ? AuditOutcome.Failed : AuditOutcome.Rejected);
            });
    }

    /// <summary>Captures one delivery attempt and the metadata committed to the outbox, if available.</summary>
    /// <example><code>await audit.DeliverAsync(row, sendAndCommit);</code></example>
    public Task<NotificationOutboxRecord> DeliverAsync(NotificationOutboxRecord row, Func<Task<NotificationOutboxRecord>> sendAndCommit) =>
        selection.Delivery
            ? this.CaptureDeliveryAsync(row, "notifications.deliver", "NotificationDelivery", sendAndCommit)
            : AuditSourceExecutor.RunIsolatedAsync(scopes, "Notifications", row.Id.ToString("D"), row.AuditHandoff, row.CorrelationId, sendAndCommit);

    /// <summary>Records the committed recovery decision for a started attempt whose lease expired.</summary>
    /// <example><code>await audit.RecordRecoveredDeliveryAsync(row);</code></example>
    public Task RecordRecoveredDeliveryAsync(NotificationOutboxRecord row) =>
        selection.Delivery
            ? this.CaptureDeliveryAsync(row, "notifications.recover-delivery", "NotificationDeliveryRecovery", () => Task.FromResult(row))
            : Task.CompletedTask;

    private Task<NotificationOutboxRecord> CaptureDeliveryAsync(NotificationOutboxRecord row, string key, string kind,
        Func<Task<NotificationOutboxRecord>> work) =>
        AuditSourceExecutor.RunWorkerAsync(scopes, "Notifications", row.Id.ToString("D"), row.AuditHandoff,
            options => options.Key(key).Kind(kind), work,
            new() { Feature = "Notifications", RequestId = row.Id.ToString("D"), Attempt = row.AttemptCount },
            starting: (_, scope) => scope.SetDetail("notification.type", AuditValue.From(row.TypeKey)),
            completed: (scope, result) =>
            {
                scope.SetDetail("notification.outcome", AuditValue.From(result?.State.ToString() ?? "NotCommitted"));
                if (result?.LastDisposition is { } disposition)
                    scope.SetDetail("notification.disposition", AuditValue.From(disposition.ToString()));
                if (result?.FailureCategory is { } category)
                    scope.SetDetail("notification.reason", AuditValue.From(category));
                scope.Complete(result?.State == NotificationDeliveryState.Accepted ? AuditOutcome.Succeeded : AuditOutcome.Failed);
            }, correlationId: row.CorrelationId);
}
