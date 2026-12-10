// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain;

using BridgingIT.DevKit.Domain.Model;

/// <summary>Selects standalone soft deletion through ISoftDeletable, without requiring auditing.</summary>
/// <typeparam name="TEntity">The entity exposing the standalone deletion marker.</typeparam>
/// <param name="options">Optional retention and visibility settings.</param>
/// <example><code>var behavior = new ActiveEntitySoftDeleteBehavior&lt;Customer&gt;();</code></example>
public sealed class ActiveEntitySoftDeleteBehavior<TEntity>(ActiveEntitySoftDeleteBehaviorOptions options = null)
    : ActiveEntityBehaviorBase<TEntity>, IActiveEntityDeletionPolicySource
    where TEntity : class, IEntity, ISoftDeletable
{
    private readonly ActiveEntitySoftDeleteBehaviorOptions options = options ?? new();

    /// <inheritdoc />
    public ActiveEntityDeletionPolicy DeletionPolicy => new(
        this.options.SoftDeleteEnabled ? ActiveEntityDeletionKind.DeletedFlag : ActiveEntityDeletionKind.HardDelete,
        this.options.ExcludeDeleted);

    /// <summary>Rejects provider-native deletion when the behavior selects row retention.</summary>
    /// <example><code>var result = await behavior.BeforeDeleteSetAsync();</code></example>
    public override Task<Result> BeforeDeleteSetAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(this.options.SoftDeleteEnabled
            ? Result.Failure(new InvalidOperationError("Set deletion does not support soft delete. Use DeleteAsync to retain each entity."))
            : Result.Success());
    }
}
