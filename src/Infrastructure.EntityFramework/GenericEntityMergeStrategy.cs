// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BridgingIT.DevKit.Domain.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

/// <summary>
/// Stages a new entity graph or merges a detached graph into tracked EF Core entities.
/// </summary>
/// <example><code>var result = await GenericEntityMergeStrategy.MergeAsync(context, incoming);</code></example>
public static class GenericEntityMergeStrategy
{
    /// <summary>
    /// Configures navigation exclusions, recursion depth, and optional logging for entity merges.
    /// </summary>
    /// <example><code>var options = new GenericEntityMergeStrategy.Options { MaxDepth = 1 };</code></example>
    public class Options
    {
        /// <summary>
        /// Gets or sets navigation names whose relationships the merge preserves.
        /// </summary>
        /// <example><code>options.IgnoredNavigations.Add("Catalog");</code></example>
        public HashSet<string> IgnoredNavigations { get; set; } = [];

        /// <summary>
        /// Gets or sets the deepest level to merge. The root is at level zero. Null allows all levels.
        /// </summary>
        /// <example><code>options.MaxDepth = 1;</code></example>
        public int? MaxDepth { get; set; }

        /// <summary>
        /// Gets or sets the logger.
        /// </summary>
        /// <example><code>options.Logger = logger;</code></example>
        public ILogger Logger { get; set; }
    }

    /// <summary>
    /// Stages a new graph or merges scalar values and loaded relationships into the tracked graph.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="context">The context for the operation.</param>
    /// <param name="incoming">The detached graph containing the requested values.</param>
    /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
    /// <returns>The tracked root on success or a failure describing why the merge could not proceed.</returns>
    /// <example><code>var result = await GenericEntityMergeStrategy.MergeAsync(context, incoming);</code></example>
    public static Task<Result<TEntity>> MergeAsync<TEntity>(
        DbContext context,
        TEntity incoming,
        CancellationToken cancellationToken = default)
        where TEntity : class, IEntity =>
        MergeAsync(context, incoming, new Options(), cancellationToken);

    /// <summary>
    /// Stages or merges an incoming entity graph using the supplied merge options.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="incoming">The detached graph containing the requested values.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
    /// <returns>The tracked root on success or a failure describing why the merge could not proceed.</returns>
    /// <remarks>
    /// When EF Core reports an unset generated root key, the strategy adds the incoming graph to the context.
    /// A null collection leaves the relationship alone. An empty collection removes the children of a loaded
    /// navigation. Use EF Core model configuration or an explicit load for nested collections to reconcile.
    /// For an <see cref="IConcurrency"/> entity whose version is mapped as a concurrency token,
    /// the submitted version becomes the expected value at save and the tracked entity receives a new version.
    /// An assigned root key that is missing or excluded by a query filter produces a <see cref="NotFoundError"/>.
    /// The caller saves the tracked graph after success and handles any <see cref="DbUpdateConcurrencyException"/>.
    /// </remarks>
    /// <example><code>var result = await GenericEntityMergeStrategy.MergeAsync(context, incoming, options);</code></example>
    public static Task<Result<TEntity>> MergeAsync<TEntity>(
        DbContext context,
        TEntity incoming,
        Options options,
        CancellationToken cancellationToken = default)
        where TEntity : class, IEntity =>
        MergeAsync(context, incoming, options, static _ => GuidGenerator.CreateSequential(), allowInsert: true, cancellationToken);

    internal static async Task<Result<TEntity>> MergeAsync<TEntity>(
        DbContext context,
        TEntity incoming,
        Options options,
        Func<int, Guid?> nextVersion,
        bool allowInsert,
        CancellationToken cancellationToken)
        where TEntity : class, IEntity
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (context is null)
        {
            return Result<TEntity>.Failure(new InvalidInputError("A DbContext is required.", nameof(context)));
        }

        if (incoming is null)
        {
            return Result<TEntity>.Failure(new InvalidInputError("An entity to merge is required.", nameof(incoming)));
        }

        if (options?.IgnoredNavigations is null)
        {
            return Result<TEntity>.Failure(new InvalidInputError("Merge options with an initialized set of ignored navigations are required.", nameof(options)));
        }

        try
        {
            var entityType = context.Model.FindEntityType(typeof(TEntity));
            if (entityType?.FindPrimaryKey() is null || entityType.IsOwned())
            {
                return Result<TEntity>.Failure(new InvalidOperationError($"{typeof(TEntity).Name} must be mapped as an EF Core entity with a key that can be queried independently."));
            }

            var incomingEntry = context.Entry(incoming);
            if (!allowInsert && (incomingEntry.State == EntityState.Added || !incomingEntry.IsKeySet))
            {
                return Result<TEntity>.Failure(new NotFoundError($"{typeof(TEntity).Name} has no persisted key to update."));
            }

            if (incomingEntry.State == EntityState.Added)
            {
                return Result<TEntity>.Success(incoming);
            }

            if (!incomingEntry.IsKeySet)
            {
                await context.AddAsync(incoming, cancellationToken);
                if (incoming is IConcurrency &&
                    incomingEntry.Metadata.FindProperty(nameof(IConcurrency.ConcurrencyVersion)) is { IsConcurrencyToken: true } version &&
                    nextVersion(0) is { } initialVersion)
                {
                    incomingEntry.Property(version).CurrentValue = initialVersion;
                }

                return Result<TEntity>.Success(incoming);
            }

            if (incoming.Id is not { } id)
            {
                return Result<TEntity>.Failure(new InvalidInputError("An entity ID is required when the key is not generated.", nameof(IEntity.Id)));
            }

            var query = context.Set<TEntity>().AsTracking();
            foreach (var navigation in entityType.GetNavigations())
            {
                if (!options.IgnoredNavigations.Contains(navigation.Name))
                {
                    query = query.Include(navigation.Name);
                }
            }

            var existing = await query.FirstOrDefaultAsync(entity => entity.Id.Equals(id), cancellationToken);
            var target = existing is null ? null : context.Entry(existing);
            if (target is null || target.State is EntityState.Added or EntityState.Deleted)
            {
                options.Logger?.LogDebug("[EntityMergeStrategy] Entity {EntityType}({EntityId}) was not found", typeof(TEntity).Name, id);
                return Result<TEntity>.Failure(new NotFoundError($"{typeof(TEntity).Name} was not found."));
            }

            await MergeTrackedAsync(target, incoming, options, nextVersion, new(ReferenceEqualityComparer.Instance), 0, cancellationToken);
            return Result<TEntity>.Success(existing);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsTransientException())
        {
            return Result<TEntity>.Failure(ex.GetFullMessage(), new ExceptionError(ex));
        }
    }

    private static async Task MergeTrackedAsync(EntityEntry target, object incoming, Options options, Func<int, Guid?> nextVersion,
        HashSet<object> visited, int depth, CancellationToken cancellationToken, IForeignKey membership = null)
    {
        if (ReferenceEquals(target.Entity, incoming))
        {
            AdvanceTrackedVersions(target, options, nextVersion, visited, depth);
            return;
        }

        if (!visited.Add(target.Entity))
        {
            return;
        }

        var submittedVersion = (incoming as IConcurrency)?.ConcurrencyVersion;
        CopyScalarValues(target, incoming, options, membership);
        options.Logger?.LogDebug("[EntityMergeStrategy] Merged values for {EntityType} at depth {Depth}", target.Metadata.Name, depth);

        if (submittedVersion is { } expected &&
            target.Metadata.FindProperty(nameof(IConcurrency.ConcurrencyVersion)) is { IsConcurrencyToken: true } version &&
            nextVersion(depth) is { } replacement)
        {
            var property = target.Property(version);
            property.CurrentValue = replacement;
            property.OriginalValue = expected;
            property.IsModified = true;
        }

        if (depth >= options.MaxDepth)
        {
            return;
        }

        foreach (var navigation in target.Metadata.GetNavigations())
        {
            if (options.IgnoredNavigations.Contains(navigation.Name) ||
                (navigation.IsOnDependent && navigation.ForeignKey == membership))
            {
                continue;
            }

            var value = navigation.GetGetter().GetClrValueUsingContainingEntity(incoming);
            if (navigation.IsCollection)
            {
                if (value is IEnumerable children && target.Collection(navigation.Name) is { IsLoaded: true } collection)
                {
                    await MergeCollectionAsync(collection, navigation.ForeignKey, children, options, nextVersion, visited, depth + 1, cancellationToken);
                }
            }
            else
            {
                await MergeReferenceAsync(target.Reference(navigation.Name), navigation, value, options, nextVersion, visited, depth + 1, cancellationToken);
            }
        }
    }

    private static void AdvanceTrackedVersions(EntityEntry target, Options options, Func<int, Guid?> nextVersion, HashSet<object> visited, int depth)
    {
        if (!visited.Add(target.Entity) || target.State is EntityState.Added or EntityState.Deleted or EntityState.Detached)
        {
            return;
        }

        target.DetectChanges();
        if ((depth == 0 || target.State == EntityState.Modified) && target.Entity is IConcurrency &&
            target.Metadata.FindProperty(nameof(IConcurrency.ConcurrencyVersion)) is { IsConcurrencyToken: true } version &&
            nextVersion(depth) is { } replacement)
        {
            // Keep the database version as the expected value across pending edits.
            var property = target.Property(version);
            property.CurrentValue = replacement;
            property.IsModified = true;
        }

        if (depth >= options.MaxDepth)
        {
            return;
        }

        foreach (var navigation in target.Navigations)
        {
            if (!navigation.IsLoaded || navigation.Metadata is not INavigation { IsOnDependent: false } ||
                options.IgnoredNavigations.Contains(navigation.Metadata.Name))
            {
                continue;
            }

            if (navigation is CollectionEntry { CurrentValue: IEnumerable children } collection)
            {
                foreach (var child in children)
                {
                    if (collection.FindEntry(child) is { } childEntry)
                    {
                        AdvanceTrackedVersions(childEntry, options, nextVersion, visited, depth + 1);
                    }
                }
            }
            else if (navigation is ReferenceEntry { TargetEntry: { } childEntry })
            {
                AdvanceTrackedVersions(childEntry, options, nextVersion, visited, depth + 1);
            }
        }
    }

    private static void CopyScalarValues(EntityEntry target, object incoming, Options options, IForeignKey membership)
    {
        // Explicit references and the concurrency policy manage their own properties.
        var preservedProperties = target.Metadata.GetNavigations()
            .Where(navigation => navigation.IsOnDependent &&
                (options.IgnoredNavigations.Contains(navigation.Name) || navigation.GetGetter().GetClrValueUsingContainingEntity(incoming) is not null))
            .SelectMany(navigation => navigation.ForeignKey.Properties)
            .ToHashSet();
        if (membership is not null)
        {
            preservedProperties.UnionWith(membership.Properties);
        }

        if (incoming is IConcurrency &&
            target.Metadata.FindProperty(nameof(IConcurrency.ConcurrencyVersion)) is { IsConcurrencyToken: true } version)
        {
            preservedProperties.Add(version);
        }

        if (preservedProperties.Count == 0)
        {
            target.CurrentValues.SetValues(incoming);
            return;
        }

        foreach (var property in target.Properties)
        {
            if (!property.Metadata.IsShadowProperty() && !preservedProperties.Contains(property.Metadata))
            {
                property.CurrentValue = property.Metadata.GetGetter().GetClrValueUsingContainingEntity(incoming);
            }
        }
    }

    private static async Task MergeReferenceAsync(ReferenceEntry reference, INavigation navigation, object incoming,
        Options options, Func<int, Guid?> nextVersion, HashSet<object> visited, int depth, CancellationToken cancellationToken)
    {
        var target = reference.TargetEntry;
        if (incoming is null)
        {
            var required = navigation.IsOnDependent ? navigation.ForeignKey.IsRequired : navigation.ForeignKey.IsRequiredDependent;
            var hasForeignKey = navigation.IsOnDependent && navigation.ForeignKey.Properties
                .All(property => reference.EntityEntry.Property(property.Name).CurrentValue is not null);
            if (!required && !hasForeignKey && target is not null)
            {
                reference.CurrentValue = null;
            }

            return;
        }

        var owned = navigation.ForeignKey.IsOwnership && !navigation.IsOnDependent;
        var key = navigation.TargetEntityType.FindPrimaryKey().Properties;
        if (target is not null && (owned || KeysEqual(key, GetKeyValues(key, incoming), GetKeyValues(key, target.Entity, target))))
        {
            await MergeTrackedAsync(target, incoming, options, nextVersion, visited, depth, cancellationToken,
                navigation.IsOnDependent ? null : navigation.ForeignKey);
            return;
        }

        // Resolve an existing principal before assigning a detached reference. EF fixes up the foreign key.
        var context = reference.EntityEntry.Context;
        if (navigation.IsOnDependent && context.Entry(incoming).IsKeySet)
        {
            var existing = await context.FindAsync(navigation.TargetEntityType.ClrType, GetKeyValues(key, incoming), cancellationToken);
            reference.CurrentValue = existing ?? incoming;
            return;
        }

        reference.CurrentValue = incoming;
    }

    private static async Task MergeCollectionAsync(CollectionEntry collection, IForeignKey membership, IEnumerable incoming,
        Options options, Func<int, Guid?> nextVersion, HashSet<object> visited, int depth, CancellationToken cancellationToken)
    {
        var key = collection.Metadata.TargetEntityType.FindPrimaryKey().Properties;
        var existingChildren = collection.CurrentValue?.Cast<object>().Select(child =>
        {
            var entry = collection.FindEntry(child);
            return (Entry: entry, Key: GetKeyValues(key, child, entry));
        }).ToArray() ?? [];
        var incomingChildren = incoming.Cast<object>().Select(child =>
            (Entity: child, Key: GetKeyValues(key, child, collection.FindEntry(child)))).ToArray();
        var accessor = collection.Metadata.GetCollectionAccessor();
        var owner = collection.EntityEntry.Entity;
        var collectionChanged = false;
        List<object> insertions = null;
        foreach (var existing in existingChildren)
        {
            if (!incomingChildren.Any(child => KeysEqual(key, existing.Key, child.Key)))
            {
                existing.Entry.State = EntityState.Deleted;
                accessor.Remove(owner, existing.Entry.Entity);
            }
        }

        foreach (var child in incomingChildren)
        {
            var match = existingChildren.FirstOrDefault(existing => KeysEqual(key, existing.Key, child.Key)).Entry;
            if (match is not null)
            {
                await MergeTrackedAsync(match, child.Entity, options, nextVersion, visited, depth, cancellationToken,
                    membership);
            }
            else
            {
                var wasDetached = collection.FindEntry(child.Entity) is null or { State: EntityState.Detached };
                if (accessor.Add(owner, child.Entity, forMaterialization: false))
                {
                    collectionChanged = true;
                    if (wasDetached)
                    {
                        if (membership.DependentToPrincipal is { } inverse)
                        {
                            var childEntry = collection.FindEntry(child.Entity) ?? collection.EntityEntry.Context.Entry(child.Entity);
                            childEntry.Reference(inverse.Name).CurrentValue = owner;
                        }

                        (insertions ??= []).Add(child.Entity);
                    }
                }
            }
        }

        if (collectionChanged)
        {
            collection.EntityEntry.DetectChanges();
        }

        if (insertions is not null)
        {
            foreach (var child in insertions)
            {
                // EF can infer an update for a generated key supplied by the caller.
                collection.FindEntry(child).State = EntityState.Added;
            }
        }
    }

    private static object[] GetKeyValues(IReadOnlyList<IProperty> key, object entity, EntityEntry entry = null) =>
        key.Select(property => property.IsShadowProperty()
            ? entry?.Property(property.Name).CurrentValue
            : property.GetGetter().GetClrValueUsingContainingEntity(entity)).ToArray();

    private static bool KeysEqual(IReadOnlyList<IProperty> key, object[] left, object[] right)
    {
        for (var index = 0; index < key.Count; index++)
        {
            if (!key[index].GetKeyValueComparer().Equals(left[index], right[index]))
            {
                return false;
            }
        }

        return true;
    }
}
