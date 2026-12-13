// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Persistence.Active;

using BridgingIT.DevKit.Domain;

/// <summary>Registers a prepared receipt batch through ActiveEntity's native event collection.</summary>
/// <example><code>order.RegisterDomainEvents(receiptEvents);</code></example>
public static class ActiveEventRegistration
{
    /// <summary>Registers each validated receipt fact in order.</summary>
    /// <example><code>order.RegisterDomainEvents(events);</code></example>
    public static void RegisterDomainEvents<TEntity, TId>(this ActiveEntity<TEntity, TId> entity, IEnumerable<IDomainEvent> events)
        where TEntity : ActiveEntity<TEntity, TId>
    {
        foreach (var item in events)
        {
            entity.RegisterDomainEvent(item);
        }
    }
}
