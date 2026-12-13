// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Repositories;

using System.Collections.Concurrent;

/// <summary>
/// Stores entities in memory by ID.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <example><code>var context = new InMemoryContext&lt;Customer&gt;();</code></example>
public class InMemoryContext<TEntity>
    where TEntity : class, IEntity
{
    private readonly object gate = new();
    private ConcurrentDictionary<object, TEntity> entities = [];
    private long revision;

    internal object GetGate() => this.gate;

    internal long GetRevision() => this.revision;

    internal InMemoryContext<TEntity> CreateSnapshot() => new(this.entities.Values);

    internal void Publish(InMemoryContext<TEntity> snapshot)
    {
        this.entities = snapshot.entities;
        this.revision++;
    }

    /// <summary>
    /// Initializes a new instance of the <c>InMemoryContext</c> class.
    /// </summary>
    public InMemoryContext()
    {
        this.entities = [];
    }

    /// <summary>
    /// Initializes a new instance of the <c>InMemoryContext</c> class.
    /// </summary>
    /// <param name="entities">The entities involved in the operation.</param>
    public InMemoryContext(IEnumerable<TEntity> entities)
    {
        if (entities is null)
        {
            return;
        }

        if (entities.Any(e => e.Id is null))
        {
            throw new ArgumentException("Entity id must cannot be null or empty.", nameof(entities));
        }

        foreach (var entity in entities)
        {
            this.entities.TryAdd(entity.Id, entity);
        }

        // this.entities = [.. entities.ToDictionary(e => e.Id)];
    }

    /// <summary>
    /// Gets the entities.
    /// </summary>
    /// <example><code>var stored = context.Entities;</code></example>
    public ICollection<TEntity> Entities
    {
        get
        {
            lock (this.gate)
            {
                return this.entities.Values;
            }
        }
    }

    /// <summary>
    /// Executes the try add operation.
    /// </summary>
    /// <param name="entity">The entity involved in the operation.</param>
    /// <returns><see langword="true"/> when the condition is met; otherwise, <see langword="false"/>.</returns>
    public bool TryAdd(TEntity entity)
    {
        if (entity is null)
        {
            return false;
        }

        lock (this.gate)
        {
            var added = this.entities.TryAdd(entity.Id, entity);
            if (added) { this.revision++; }

            return added;
        }
    }

    /// <summary>
    /// Executes the try get operation.
    /// </summary>
    /// <param name="id">The entity identifier.</param>
    /// <param name="entity">The entity involved in the operation.</param>
    /// <returns><see langword="true"/> when the condition is met; otherwise, <see langword="false"/>.</returns>
    public bool TryGet(object id, out TEntity entity)
    {
        if (id is null)
        {
            entity = null;

            return false;
        }

        lock (this.gate)
        {
            return this.entities.TryGetValue(id, out entity);
        }
    }

    /// <summary>
    /// Executes the try remove operation.
    /// </summary>
    /// <param name="id">The entity identifier.</param>
    /// <param name="entity">The entity involved in the operation.</param>
    /// <returns><see langword="true"/> when the condition is met; otherwise, <see langword="false"/>.</returns>
    public bool TryRemove(object id, out TEntity entity)
    {
        if (id is null)
        {
            entity = null;

            return false;
        }

        lock (this.gate)
        {
            var removed = this.entities.TryRemove(id, out entity);
            if (removed) { this.revision++; }

            return removed;
        }
    }

    /// <summary>
    /// Executes the try update operation.
    /// </summary>
    /// <param name="entity">The entity involved in the operation.</param>
    /// <returns><see langword="true"/> when the condition is met; otherwise, <see langword="false"/>.</returns>
    public bool TryUpdate(TEntity entity)
    {
        lock (this.gate)
        {
            if (entity is null || !this.entities.TryGetValue(entity.Id, out var existing))
            {
                return false;
            }

            var updated = this.entities.TryUpdate(entity.Id, entity, existing);
            if (updated) { this.revision++; }

            return updated;
        }
    }

    /// <summary>
    /// Executes the clear operation.
    /// </summary>
    public void Clear()
    {
        lock (this.gate)
        {
            this.entities.Clear();
            this.revision++;
        }
    }
}
