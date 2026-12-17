// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Messaging.Dashboard.Pages;

using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Common;

/// <summary>Groups the handlers of one message with the broker's optional type-level control state.</summary>
/// <param name="MessageType">Qualified message type when declared in this host, otherwise the name supplied by the broker.</param>
/// <param name="Handlers">Distinct subscribers with their module names when available.</param>
/// <param name="BrokerType">The exact message type key reported by the broker for pause and resume.</param>
/// <param name="IsPaused">The state reported by the broker, or null when the type has no reported state.</param>
/// <example><code>var groups = MessageSubscriptionGroup.Build(registrations, subscriptions, accessors);</code></example>
public sealed record MessageSubscriptionGroup(string MessageType, IReadOnlyList<MessageSubscriber> Handlers, string BrokerType, bool? IsPaused)
{
    /// <summary>Matches startup declarations to broker reports without constructing any handlers.</summary>
    /// <example><code>var groups = MessageSubscriptionGroup.Build(registrations, [], []);</code></example>
    public static IReadOnlyList<MessageSubscriptionGroup> Build(
        IEnumerable<MessageSubscriptionRegistration> registrations,
        IEnumerable<BrokerMessageSubscriptionInfo> subscriptions,
        IEnumerable<IModuleContextAccessor> accessors)
    {
        var reported = subscriptions.ToLookup(s => s.MessageType, StringComparer.Ordinal);
        var groups = new List<MessageSubscriptionGroup>();
        var declared = new HashSet<(string Message, string Handler)>();
        foreach (var group in registrations.Distinct().GroupBy(r => r.MessageType))
        {
            // The broker uses PrettyName(false) for actions. Keep the actual type as the grouping key.
            var key = group.Key.PrettyName(false);
            var handlers = new List<MessageSubscriber>();
            foreach (var registration in group.OrderBy(r => r.HandlerType.FullName, StringComparer.Ordinal))
            {
                var handler = registration.HandlerType;
                declared.Add((key, handler.FullName));
                handlers.Add(new(handler.FullName, accessors.Find(handler)?.Name));
            }

            groups.Add(new(group.Key.FullPrettyName(false), handlers, key, reported[key].FirstOrDefault()?.IsMessageTypePaused));
        }

        // Preserve subscriptions supplied only by the broker, including the built-in alive probe.
        foreach (var group in reported)
        {
            var extra = group.Where(s => !declared.Contains((s.MessageType, s.HandlerType)))
                .Select(s => new MessageSubscriber(s.HandlerType, null)).Distinct().ToArray();
            if (extra.Length == 0) continue;

            var index = groups.FindIndex(g => g.BrokerType == group.Key);
            if (index < 0)
            {
                groups.Add(new(group.Key, extra, group.Key, group.First().IsMessageTypePaused));
            }
            else
            {
                var existing = groups[index];
                groups[index] = existing with { Handlers = [.. existing.Handlers, .. extra] };
            }
        }

        return groups.OrderBy(g => g.MessageType, StringComparer.Ordinal).ToArray();
    }
}

/// <summary>Identifies a subscribed handler and the module that owns it, if known.</summary>
/// <example><code>var name = subscriber.ModuleName;</code></example>
public sealed record MessageSubscriber(string HandlerType, string ModuleName);
