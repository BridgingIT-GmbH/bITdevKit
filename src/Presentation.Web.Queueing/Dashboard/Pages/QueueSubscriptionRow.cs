// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Queueing.Dashboard.Pages;

using BridgingIT.DevKit.Application.Queueing;
using BridgingIT.DevKit.Common;

/// <summary>Describes a queue handler and the operational state reported for its subscription, if available.</summary>
/// <param name="MessageType">Qualified message type when known, otherwise the broker's message key.</param>
/// <param name="HandlerType">Full name of the handler.</param>
/// <param name="ModuleName">The handler's module, if a module accessor recognized its type.</param>
/// <param name="Report">The broker's original queue name, message key and control state, or null for a declaration only.</param>
/// <param name="HasConflict">Whether the host declared multiple subscriptions for one broker key.</param>
/// <example><code>var rows = QueueSubscriptionRow.Build(store.Subscriptions, reports, accessors);</code></example>
public sealed record QueueSubscriptionRow(
    string MessageType, string HandlerType, string ModuleName, QueueSubscriptionInfo Report, bool HasConflict)
{
    /// <summary>Matches exact message and handler pairs while retaining subscriptions known to only one source.</summary>
    /// <example><code>var declarations = QueueSubscriptionRow.Build(store.Subscriptions, [], []);</code></example>
    public static IReadOnlyList<QueueSubscriptionRow> Build(
        IEnumerable<QueueSubscriptionRegistration> registrations,
        IEnumerable<QueueSubscriptionInfo> reports,
        IEnumerable<IModuleContextAccessor> accessors)
    {
        var declared = registrations.Distinct().ToLookup(r => r.MessageType.PrettyName(false), StringComparer.OrdinalIgnoreCase);
        var reported = reports.DistinctBy(r => (r.QueueName, r.MessageType, r.HandlerType)).ToLookup(r => (r.MessageType, r.HandlerType));
        var matched = new HashSet<QueueSubscriptionInfo>();
        var rows = new List<QueueSubscriptionRow>();
        foreach (var group in declared)
        {
            var conflict = group.Count() > 1;
            foreach (var pair in group)
            {
                var message = pair.MessageType.FullPrettyName(false);
                var handler = pair.HandlerType.FullName;
                var module = accessors.Find(pair.HandlerType)?.Name;
                // Two CLR types can share the same short broker key. Never guess which one the broker reported.
                var matches = reported[(pair.MessageType.PrettyName(false), handler)];
                if (!matches.Any() || (conflict && group.Count(r => r.HandlerType.FullName == handler) > 1))
                {
                    rows.Add(new(message, handler, module, null, conflict));
                    continue;
                }

                foreach (var report in matches)
                {
                    matched.Add(report);
                    rows.Add(new(message, handler, module, report, conflict));
                }
            }
        }

        foreach (var report in reported.SelectMany(group => group).Where(r => !matched.Contains(r)))
        {
            rows.Add(new(report.MessageType, report.HandlerType, null, report, false));
        }

        return rows.OrderBy(r => r.Report?.QueueName, StringComparer.Ordinal)
            .ThenBy(r => r.MessageType, StringComparer.Ordinal)
            .ThenBy(r => r.HandlerType, StringComparer.Ordinal).ToArray();
    }
}
