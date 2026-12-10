// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain;

using BridgingIT.DevKit.Domain.Model;

/// <summary>Identifies the state selected by an ActiveEntity deletion behavior.</summary>
/// <example><code>var kind = ActiveEntityDeletionKind.AuditState;</code></example>
public enum ActiveEntityDeletionKind
{
    /// <summary>No deletion behavior has been configured.</summary>
    Unconfigured,

    /// <summary>The behavior explicitly selects physical deletion.</summary>
    HardDelete,

    /// <summary>Deletion is retained in an auditable entity's audit state.</summary>
    AuditState,

    /// <summary>Deletion is retained through the standalone soft-delete marker.</summary>
    DeletedFlag
}

/// <summary>Describes the immutable deletion policy of one ActiveEntity operation.</summary>
/// <param name="Kind">The deletion mode selected by the behavior.</param>
/// <param name="ExcludeDeleted">Whether normal reads exclude retained rows.</param>
/// <param name="AuditUserIdentity">The actor used for audited deletion.</param>
/// <example><code>var policy = new ActiveEntityDeletionPolicy(ActiveEntityDeletionKind.AuditState, AuditUserIdentity: "buyer");</code></example>
public sealed record ActiveEntityDeletionPolicy(
    ActiveEntityDeletionKind Kind,
    bool ExcludeDeleted = true,
    string AuditUserIdentity = null)
{
    /// <summary>Gets the policy used when no behavior owns deletion.</summary>
    /// <example><code>var policy = ActiveEntityDeletionPolicy.Unconfigured;</code></example>
    public static ActiveEntityDeletionPolicy Unconfigured { get; } = new(ActiveEntityDeletionKind.Unconfigured, false);

    /// <summary>Gets whether deletion retains the entity.</summary>
    /// <example><code>var retained = policy.SoftDeleteEnabled;</code></example>
    public bool SoftDeleteEnabled => this.Kind is ActiveEntityDeletionKind.AuditState or ActiveEntityDeletionKind.DeletedFlag;

    /// <summary>Gets the selected deletion state without requiring a second interface.</summary>
    /// <example><code>var deleted = policy.GetDeletedState(order);</code></example>
    public bool? GetDeletedState(IEntity entity) => this.Kind switch
    {
        ActiveEntityDeletionKind.AuditState => (entity as IAuditable)?.AuditState?.Deleted,
        ActiveEntityDeletionKind.DeletedFlag => (entity as ISoftDeletable)?.Deleted,
        _ => null
    };

    /// <summary>Checks whether the selected state marks the entity as deleted.</summary>
    /// <example><code>var deleted = policy.IsDeleted(order);</code></example>
    public bool IsDeleted(IEntity entity) => this.GetDeletedState(entity) == true;

    /// <summary>Validates that deletion has an explicit policy for a marked entity.</summary>
    /// <example><code>var result = policy.ValidateDeletion(order);</code></example>
    public Result ValidateDeletion(IEntity entity) =>
        this.Kind == ActiveEntityDeletionKind.Unconfigured && entity is IAuditable or ISoftDeletable
            ? Result.Failure(new InvalidOperationError("Configure AddAuditStateBehavior or AddSoftDeleteBehavior before deleting this entity. Disable soft delete explicitly to select physical deletion."))
            : Result.Success();

    /// <summary>Marks a stored entity using the selected state and validates the marker's effect.</summary>
    /// <example><code>var result = policy.MarkDeleted(storedOrder);</code></example>
    public Result MarkDeleted(IEntity entity)
    {
        if (this.Kind == ActiveEntityDeletionKind.AuditState && entity is IAuditable audited)
        {
            audited.AuditState ??= new AuditState();
            audited.AuditState.SetDeleted(this.AuditUserIdentity, "Entity deleted");
            return Result.Success();
        }

        if (this.Kind == ActiveEntityDeletionKind.DeletedFlag && entity is ISoftDeletable marked)
        {
            marked.SetDeleted();
            return marked.Deleted == true ? Result.Success()
                : Result.Failure(new InvalidOperationError("ISoftDeletable.SetDeleted() must set Deleted to true."));
        }

        return Result.Failure(new InvalidOperationError("The entity does not support the configured soft-delete policy."));
    }
}
